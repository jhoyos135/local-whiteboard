using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Automation;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

internal static class Program
{
    private const string Title = "Reference workload notebook";
    private const int CropWidth = 280;
    private const int CropHeight = 200;
    private const int ReplayRate = 120;
    private const int TrialSeconds = 3;
    private const uint LeftDown = 0x0002;
    private const uint LeftUp = 0x0004;
    private const uint MiddleDown = 0x0020;
    private const uint MiddleUp = 0x0040;
    private const uint Wheel = 0x0800;
    private const int WaitTimeout = unchecked((int)0x887A0027);
    private const int StillDrawing = unchecked((int)0x887A000A);
    private const uint AncestorRoot = 2;
    private static readonly ConcurrentQueue<Frame> Frames = new();
    private static readonly List<CaptureLoss> CaptureLosses = [];
    private static readonly List<long> PointerOnlyUpdates = [];
    private static readonly List<Phase> Phases = new();
    private static readonly List<InputUpdate> InputUpdates = new();
    private static IReadOnlyList<WindowsDisplayClock.DisplayClockSample> DisplayClockSamples = [];
    private static DisplayMode? CaptureMode;

    [MTAThread]
    private static int Main(string[] args)
    {
        if (args.Length is < 2 or > 3 || args.Length == 3 && args[2] is not ("--immediate" or "--display-clock"))
        {
            Console.Error.WriteLine("Use APP_EXE FRESH_REFERENCE_FIXTURE [--immediate|--display-clock] in an unlocked Windows desktop.");
            return 2;
        }
        var immediate = args.Length == 3 && args[2] == "--immediate";
        var displayClock = args.Length == 3 && args[2] == "--display-clock";

        var previousForeground = GetForegroundWindow();
        var foundCursor = GetCursorPos(out var originalCursor);
        Process? app = null;
        nint targetWindow = 0;
        try
        {
            var executable = Path.GetFullPath(args[0]);
            var fixture = Path.GetFullPath(args[1]);
            var canvas = ValidateInputs(executable, fixture);
            var info = new ProcessStartInfo(executable) { WorkingDirectory = Path.GetDirectoryName(executable)! };
            info.ArgumentList.Add("--data-root");
            info.ArgumentList.Add(Path.Combine(fixture, "Data"));
            app = Process.Start(info) ?? throw new IOException("Could not start the isolated package.");
            var window = Wait(() => FindWindow(app, "Local Whiteboard"));
            var item = Wait(() => Find(window, Title, ControlType.ListItem));
            ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
            var open = Wait(() => Find(window, "Open selected", ControlType.Button));
            ((InvokePattern)open.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
            window = Wait(() => FindWindow(app, Title + " — Local Whiteboard"));
            var board = Wait(() => Find(window, "Drawing surface", ControlType.Pane));
            var fitName = canvas ? "Fit canvas content" : "Fit entire page";
            var fit = (InvokePattern)Wait(() => Find(window, fitName, ControlType.Button)).GetCurrentPattern(InvokePattern.Pattern);
            var bounds = board.Current.BoundingRectangle;
            if (bounds.IsEmpty || bounds.Width < CropWidth + 12 || bounds.Height < CropHeight + 12)
                throw new IOException("The visible drawing surface is too small to scope capture safely.");
            var center = new Pt { X = (int)(bounds.Left + bounds.Width / 2), Y = (int)(bounds.Top + bounds.Height / 2) };
            targetWindow = new IntPtr(window.Current.NativeWindowHandle);
            _ = SetForegroundWindow(targetWindow);
            board.SetFocus();
            VerifyTarget(targetWindow, center);
            using var cancel = new CancellationTokenSource();
            using var ready = new ManualResetEventSlim();
            var capture = Task.Run(() => Capture(targetWindow, center, cancel.Token, ready, displayClock));
            try
            {
                if (!ready.Wait(TimeSpan.FromSeconds(10)))
                {
                    if (capture.IsCompleted)
                        capture.GetAwaiter().GetResult();
                    throw new IOException("DXGI did not start capture.");
                }
                _ = Wait(() => OwnsPoint(targetWindow, center) && IsMarker(GetDesktopPixel(center.X, center.Y)) ? "visible" : null);
                if (immediate)
                {
                    var referencePage = Wait(() => Find(window, "1. Reference page", ControlType.ListItem));
                    var neighbor = Wait(() => Find(window, "2. Neighbor page", ControlType.ListItem));
                    for (var trial = 1; trial <= 2; trial++)
                    {
                        fit.Invoke();
                        ((SelectionItemPattern)neighbor.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                        _ = WaitForPixel(targetWindow, center, IsPaper);
                        ((SelectionItemPattern)referencePage.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
                        var visible = WaitForPixel(targetWindow, center, IsMarker);
                        Drive("pan", trial, targetWindow, center, visible);
                    }
                }
                else
                {
                    for (var trial = 1; trial <= 2; trial++)
                    {
                        foreach (var mode in new[] { "ink", "pan", "zoom" })
                        {
                            if (capture.IsCompleted)
                                capture.GetAwaiter().GetResult();
                            fit.Invoke();
                            Thread.Sleep(400);
                            Drive(mode, trial, targetWindow, center);
                        }
                    }
                }
            }
            finally { cancel.Cancel(); capture.GetAwaiter().GetResult(); }
            var all = Frames.ToArray();
            var observations = 0;
            var incompletePhases = 0;
            var phaseCaptureHealth = new List<PhaseCaptureHealth>(Phases.Count);
            foreach (var phase in Phases)
            {
                var start = phase.Start + Stopwatch.Frequency / 10;
                var end = phase.End - Stopwatch.Frequency / 10;
                var records = all.Where(frame => frame.Qpc >= start && frame.Qpc <= end).ToArray();
                var losses = CaptureLosses.Where(loss => loss.Qpc >= start && loss.Qpc <= end).ToArray();
                var health = new PhaseCaptureHealth(phase.Name, phase.Trial, records.Length,
                    PointerOnlyUpdates.Count(qpc => qpc >= start && qpc <= end),
                    records.Count(frame => frame.LastMouseUpdateQpc != 0),
                    records.Count(frame => frame.DirtyRectsCoalesced),
                    records.Count(frame => frame.ProtectedContentMaskedOut),
                    losses.Count(loss => loss.Reason == CaptureLossReason.CropOwnership),
                    losses.Count(loss => loss.Reason == CaptureLossReason.StagingExhausted),
                    losses.Count(loss => loss.Reason == CaptureLossReason.ReadbackIncomplete));
                phaseCaptureHealth.Add(health);
                if (losses.Length > 0)
                {
                    incompletePhases++;
                    Console.WriteLine($"{phase.Name} {phase.Trial} lost {losses.Length} capture observations " +
                        $"(crop ownership {health.CropOwnershipLosses}, staging {health.StagingLosses}, " +
                        $"readback {health.ReadbackLosses}).");
                }
                var changed = records.Where(frame => frame.Changed).ToArray();
                var intervals = changed.Zip(changed.Skip(1), (left, right) => Milliseconds(right.Qpc - left.Qpc)).ToArray();
                if (intervals.Length == 0)
                {
                    Console.WriteLine("Insufficient changed desktop pixels during " + phase.Name);
                    continue;
                }
                observations++;
                var sorted = intervals.Order().ToArray();
                double P(double percentile) => sorted[(int)Math.Ceiling(percentile * sorted.Length) - 1];
                int over = intervals.Count(time => time > 50);
                var elapsed = Milliseconds(changed[^1].Qpc - changed[0].Qpc) / 1000;
                var coalesced = records.Sum(frame => Math.Max(0, (int)frame.Accumulated - 1));
                Console.WriteLine($"{phase.Name} {phase.Trial}: changed {changed.Length}, {intervals.Length / elapsed:F1} fps, " +
                    $"median {P(.5):F2}, p95 {P(.95):F2}, p99 {P(.99):F2}, max {P(1):F2} ms, " +
                    $"stalls >50 ms {over}, coalesced {coalesced}, sent {phase.Sent} input updates, late >2 ms {phase.Late}.");
                if (phase.PageVisibleQpc is { } visible)
                {
                    var early = all.Where(frame => frame.Changed && frame.Qpc >= phase.Start &&
                        frame.Qpc <= phase.Start + Stopwatch.Frequency * 3 / 4).ToArray();
                    var earlyTimings = early.Zip(early.Skip(1), (left, right) => Milliseconds(right.Qpc - left.Qpc)).ToArray();
                    if (early.Length > 0)
                        Console.WriteLine($"  Motion started {Milliseconds(phase.Start - visible):F2} ms after the visible page marker. " +
                            $"First changed frame in {Milliseconds(early[0].Qpc - phase.Start):F2} ms, " +
                            $"first 750 ms longest frame gap {earlyTimings.DefaultIfEmpty(0).Max():F2} ms.");
                }
            }
            var result = Path.Combine(fixture, "desktop-present-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(result, JsonSerializer.Serialize(new
            {
                ProcessId = app.Id, Executable = executable, ExecutableSha256 = HashFile(executable),
                AssemblySha256 = HashFile(Path.Combine(info.WorkingDirectory, "LocalWhiteboard.dll")),
                PresentationCoreSha256 = HashFile(Path.Combine(info.WorkingDirectory, "PresentationCore.dll")),
                WpfGraphicsSha256 = HashFile(Path.Combine(info.WorkingDirectory, "wpfgfx_cor3.dll")),
                FixtureManifestSha256 = HashFile(Path.Combine(fixture, "reference-workload.json")),
                PageLayout = canvas ? "Canvas" : "Paper", FitControl = fitName,
                StopwatchFrequency = Stopwatch.Frequency, Display = CaptureMode, DisplayClockSamples,
                Crop = new { CenterX = center.X, CenterY = center.Y, Width = CropWidth, Height = CropHeight },
                Phases, InputUpdates, Frames = all, PhaseCaptureHealth = phaseCaptureHealth, CaptureLosses, PointerOnlyUpdates
            }, new JsonSerializerOptions { WriteIndented = true, Converters = { new JsonStringEnumConverter() } }));
            Console.WriteLine(result);
            return observations == Phases.Count && incompletePhases == 0 ? 0 : 1;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally
        {
            var ownedForeground = targetWindow != 0 && GetForegroundWindow() == targetWindow;
            if (app is { HasExited: false })
            {
                _ = app.CloseMainWindow();
                if (!app.WaitForExit(10_000))
                    app.Kill();
            }
            app?.Dispose();
            if (ownedForeground && previousForeground != 0)
                _ = SetForegroundWindow(previousForeground);
            if (ownedForeground && foundCursor)
                _ = SetCursorPos(originalCursor.X, originalCursor.Y);
        }
    }

    private static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static bool ValidateInputs(string executable, string fixture)
    {
        var dir = Path.GetDirectoryName(executable)!;
        if (!string.Equals(Path.GetFileName(executable), "LocalWhiteboard.exe", StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(executable) || !File.Exists(Path.Combine(dir, "coreclr.dll")) ||
            !File.Exists(Path.Combine(dir, "PresentationFramework.dll")))
            throw new ArgumentException("Supply an extracted self-contained LocalWhiteboard.exe.");

        var temporary = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        var data = Path.Combine(fixture, "Data");
        if (!fixture.StartsWith(temporary, StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(data) || File.Exists(Path.Combine(data, "preferences.json")))
            throw new ArgumentException("Prepare a fresh reference fixture under the Windows temporary folder.");
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(fixture, "reference-workload.json")));
        var root = manifest.RootElement;
        if (root.GetProperty("Pages").GetInt32() != 100 || root.GetProperty("Strokes").GetInt32() != 2_000 ||
            root.GetProperty("SamplesPerStroke").GetInt32() != 100 || root.GetProperty("Images").GetInt32() != 10 ||
            root.GetProperty("OtherObjects").GetInt32() != 100)
            throw new ArgumentException("The fixture does not match the reference workload.");
        return root.TryGetProperty("Canvas", out var canvas) && canvas.GetBoolean();
    }

    private static unsafe void Capture(nint window, Pt center, CancellationToken cancel,
        ManualResetEventSlim ready, bool sampleClock)
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint index = 0; factory.EnumAdapters1(index, out var adapter).Success; ++index)
        {
            using (adapter)
            {
                for (uint id = 0; adapter.EnumOutputs(id, out var output).Success; ++id)
                {
                    using (output)
                    {
                        var display = output.Description;
                        var coords = display.DesktopCoordinates;
                        if (center.X - CropWidth / 2 < coords.Left || center.X + CropWidth / 2 > coords.Right ||
                            center.Y - CropHeight / 2 < coords.Top || center.Y + CropHeight / 2 > coords.Bottom)
                            continue;
                        if (display.Rotation is not (ModeRotation.Identity or ModeRotation.Unspecified))
                            throw new IOException("This trial requires normal monitor orientation.");
                        using var output1 = output.QueryInterface<IDXGIOutput1>();
                        D3D11.D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport, null, out var dev).CheckError();
                        using var device = dev!;
                        using var context = device.ImmediateContext;
                        using var duplicate = output1.DuplicateOutput(device);
                        var rate = duplicate.Description.ModeDescription.RefreshRate;
                        CaptureMode = new DisplayMode(display.DeviceName, coords.Right - coords.Left,
                            coords.Bottom - coords.Top, rate.Numerator, rate.Denominator);
                        Console.WriteLine($"Capture display {display.DeviceName}, {coords.Right - coords.Left}x{coords.Bottom - coords.Top}, refresh {rate.Numerator}/{rate.Denominator}.");
                        var region = new Box(center.X - coords.Left - CropWidth / 2, center.Y - coords.Top - CropHeight / 2, 0,
                            center.X - coords.Left + CropWidth / 2, center.Y - coords.Top + CropHeight / 2, 1);
                        var description = new Texture2DDescription(Format.B8G8R8A8_UNorm, CropWidth, CropHeight, 1, 1,
                            BindFlags.None, ResourceUsage.Staging, CpuAccessFlags.Read);
                        var buffers = Enumerable.Range(0, 6).Select(_ => device.CreateTexture2D(description)).ToArray();
                        var free = new Queue<ID3D11Texture2D>(buffers);
                        var waiting = new Queue<(ID3D11Texture2D Texture, OutduplFrameInfo Native, long Acquired)>();
                        var last = new byte[CropWidth * CropHeight * 4];
                        using var clockCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        var clock = sampleClock
                            ? Task.Factory.StartNew(() => WindowsDisplayClock.Read(display.DeviceName, clockCancellation.Token),
                                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                            : null;
                        try
                        {
                            ready.Set();
                            while (!cancel.IsCancellationRequested)
                            {
                                Drain();
                                var result = duplicate.AcquireNextFrame(10, out var data, out var resource);
                                if (result.Code == WaitTimeout)
                                    continue;
                                result.CheckError();
                                var acquired = Stopwatch.GetTimestamp();
                                try
                                {
                                    using (resource)
                                    {
                                        // LastPresentTime is zero for cursor-only updates. Never map pixels from an
                                        // area covered by other windows. Only the crop is copied into a CPU buffer.
                                        if (data.LastPresentTime == 0)
                                        {
                                            if (data.LastMouseUpdateTime != 0)
                                                PointerOnlyUpdates.Add(data.LastMouseUpdateTime);
                                            continue;
                                        }
                                        if (!OwnsCrop(window, center))
                                        {
                                            CaptureLosses.Add(new CaptureLoss(data.LastPresentTime, acquired,
                                                data.AccumulatedFrames, CaptureLossReason.CropOwnership));
                                            continue;
                                        }
                                        if (!free.TryDequeue(out var staging))
                                        {
                                            CaptureLosses.Add(new CaptureLoss(data.LastPresentTime, acquired,
                                                data.AccumulatedFrames, CaptureLossReason.StagingExhausted));
                                            continue;
                                        }
                                        using var texture = resource.QueryInterface<ID3D11Texture2D>();
                                        context.CopySubresourceRegion(staging, 0, 0, 0, 0, texture, 0, region);
                                        context.Flush();
                                        waiting.Enqueue((staging, data, acquired));
                                    }
                                }
                                finally { duplicate.ReleaseFrame(); }
                            }
                            Drain();
                            foreach (var unfinished in waiting)
                                CaptureLosses.Add(new CaptureLoss(unfinished.Native.LastPresentTime, unfinished.Acquired,
                                    unfinished.Native.AccumulatedFrames, CaptureLossReason.ReadbackIncomplete));
                        }
                        finally
                        {
                            foreach (var texture in buffers) texture.Dispose();
                            Console.WriteLine($"Capture buffer exhausted {CaptureLosses.Count(loss => loss.Reason == CaptureLossReason.StagingExhausted)} times.");
                            if (clock is not null)
                            {
                                clockCancellation.Cancel();
                                DisplayClockSamples = clock.GetAwaiter().GetResult();
                            }
                        }

                        void Drain()
                        {
                            while (waiting.TryPeek(out var sample))
                            {
                                var result = context.Map(sample.Texture, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.DoNotWait, out var mapped);
                                if (result.Code == StillDrawing)
                                    return;
                                result.CheckError();
                                var changedRows = 0;
                                try
                                {
                                    for (var row = 0; row < CropHeight; ++row)
                                    {
                                        var pixels = new ReadOnlySpan<byte>((byte*)mapped.DataPointer + row * mapped.RowPitch, CropWidth * 4);
                                        var previous = last.AsSpan(row * CropWidth * 4, CropWidth * 4);
                                        if (!pixels.SequenceEqual(previous))
                                            changedRows++;
                                        pixels.CopyTo(previous);
                                    }
                                }
                                finally { context.Unmap(sample.Texture, 0); }
                                waiting.Dequeue();
                                free.Enqueue(sample.Texture);
                                var native = sample.Native;
                                Frames.Enqueue(new Frame(native.LastPresentTime, native.AccumulatedFrames, changedRows > 0,
                                    sample.Acquired, Stopwatch.GetTimestamp(), changedRows, native.LastMouseUpdateTime,
                                    native.LastMouseUpdateTime == 0 ? null : native.PointerPosition.Visible,
                                    native.RectsCoalesced, native.ProtectedContentMaskedOut));
                            }
                        }
                        return;
                    }
                }
            }
        }
        throw new IOException("No DXGI output owns the writing-surface coordinates.");
    }

    private static void Drive(string mode, int trial, nint window, Pt center, long? pageVisibleQpc = null)
    {
        var origin = new Pt { X = center.X - 90, Y = center.Y - 72 };
        VerifyTarget(window, origin);
        SetCursorPos(origin.X, origin.Y);
        if (pageVisibleQpc is null)
            Thread.Sleep(300);
        var down = mode == "ink" ? LeftDown : mode == "pan" ? MiddleDown : 0;
        int late = 0;
        var start = Stopwatch.GetTimestamp();
        if (down != 0) mouse_event(down, 0, 0, 0, 0);
        try
        {
            for (int index = 0; index < ReplayRate * TrialSeconds; ++index)
            {
                var when = start + index * Stopwatch.Frequency / ReplayRate;
                while (Stopwatch.GetTimestamp() < when)
                    Thread.SpinWait(20);
                if (Milliseconds(Stopwatch.GetTimestamp() - when) > 2)
                    late++;
                if (mode == "zoom")
                {
                    VerifyTarget(window, origin);
                    // Keep each sweep monotonic. Opposite deltas in one refresh can cancel
                    // before presentation, making a correct frame look like a pacing gap.
                    mouse_event(Wheel, 0, 0, unchecked((uint)(trial == 1 ? 1 : -1)), 0);
                    InputUpdates.Add(new InputUpdate(mode, trial, when, Stopwatch.GetTimestamp(), origin.X, origin.Y));
                    continue;
                }
                var time = index / (double)ReplayRate;
                var inkAngle = Math.PI * time * 2.3;
                var panAngle = time * 9;
                // Keep motion through each turn after rounding to whole screen pixels.
                var point = mode == "ink"
                    ? new Pt
                    {
                        X = center.X + (int)(90 * Math.Cos(inkAngle)),
                        Y = center.Y - 72 + (trial - 1) * 25 + (int)(32 * time + 21 * Math.Sin(inkAngle))
                    }
                    : new Pt
                    {
                        X = center.X + (int)(70 * Math.Sin(panAngle)),
                        Y = center.Y + (int)(45 * Math.Cos(panAngle))
                    };
                VerifyTarget(window, point);
                SetCursorPos(point.X, point.Y);
                InputUpdates.Add(new InputUpdate(mode, trial, when, Stopwatch.GetTimestamp(), point.X, point.Y));
            }
        }
        finally
        {
            if (down != 0) mouse_event(down == LeftDown ? LeftUp : MiddleUp, 0, 0, 0, 0);
        }
        var end = Stopwatch.GetTimestamp();
        Phases.Add(new Phase(mode, trial, start, end, ReplayRate * TrialSeconds, late, pageVisibleQpc));
        Thread.Sleep(600);
    }

    private static void VerifyTarget(nint window, Pt point)
    {
        if (GetForegroundWindow() != window || !OwnsPoint(window, point))
            throw new IOException("The target point is not in the foreground test window.");
    }

    private static bool OwnsPoint(nint window, Pt point) =>
        window != 0 && GetAncestor(WindowFromPoint(point), AncestorRoot) == window;

    private static bool OwnsCrop(nint window, Pt center)
    {
        var left = center.X - CropWidth / 2;
        var top = center.Y - CropHeight / 2;
        var right = left + CropWidth - 1;
        var bottom = top + CropHeight - 1;
        return OwnsPoint(window, center) &&
            OwnsPoint(window, new Pt { X = left, Y = top }) &&
            OwnsPoint(window, new Pt { X = right, Y = top }) &&
            OwnsPoint(window, new Pt { X = left, Y = bottom }) &&
            OwnsPoint(window, new Pt { X = right, Y = bottom });
    }

    private static double Milliseconds(long ticks) => ticks * 1000d / Stopwatch.Frequency;

    private static AutomationElement? FindWindow(Process app, string title) =>
        AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id),
            new PropertyCondition(AutomationElement.NameProperty, title),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)));

    private static AutomationElement? Find(AutomationElement owner, string name, ControlType type) =>
        owner.FindFirst(TreeScope.Descendants, new AndCondition(new PropertyCondition(AutomationElement.NameProperty, name),
            new PropertyCondition(AutomationElement.ControlTypeProperty, type)));

    private static T Wait<T>(Func<T?> probe) where T : class
    {
        long start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start).TotalSeconds < 25)
        {
            try { if (probe() is T result) return result; } catch (ElementNotAvailableException) { }
            Thread.Sleep(100);
        }
        throw new IOException("Timed out finding the isolated app window/element.");
    }

    private static bool IsMarker(uint rgb) =>
        (byte)rgb >= 216 && (byte)(rgb >> 8) <= 40 && (byte)(rgb >> 16) is >= 145 and <= 196;

    private static bool IsPaper(uint rgb) => rgb != uint.MaxValue &&
        (byte)rgb >= 238 && (byte)(rgb >> 8) >= 238 && (byte)(rgb >> 16) >= 238;

    private static long WaitForPixel(nint window, Pt point, Func<uint, bool> predicate)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(15))
        {
            VerifyTarget(window, point);
            if (predicate(GetDesktopPixel(point.X, point.Y)))
                return Stopwatch.GetTimestamp();
            Thread.Sleep(1);
        }
        throw new IOException("The expected paper or image marker did not reach the screen.");
    }

    private static uint GetDesktopPixel(int x, int y)
    {
        var dc = GetDC(IntPtr.Zero);
        try { return GetPixel(dc, x, y); }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    private sealed record Frame(long Qpc, uint Accumulated, bool Changed, long AcquiredQpc, long ReadbackQpc,
        int ChangedRows, long LastMouseUpdateQpc, bool? PointerReportedSeparate, bool DirtyRectsCoalesced,
        bool ProtectedContentMaskedOut);
    private enum CaptureLossReason { CropOwnership, StagingExhausted, ReadbackIncomplete }
    private sealed record CaptureLoss(long Qpc, long AcquiredQpc, uint Accumulated, CaptureLossReason Reason);
    private sealed record PhaseCaptureHealth(string Name, int Trial, int MappedFrames, int PointerOnlyUpdates,
        int FramesWithMouseUpdates, int FramesWithCoalescedDirtyRects, int FramesWithMaskedContent,
        int CropOwnershipLosses, int StagingLosses, int ReadbackLosses);
    private sealed record Phase(string Name, int Trial, long Start, long End, int Sent, int Late, long? PageVisibleQpc);
    private sealed record InputUpdate(string Name, int Trial, long ScheduledQpc, long ReturnedQpc, int? X = null, int? Y = null);
    private sealed record DisplayMode(string Name, int Width, int Height, uint RefreshNumerator, uint RefreshDenominator);
    [StructLayout(LayoutKind.Sequential)]
    private struct Pt { public int X, Y; }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Pt point);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(Pt point);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, nint extra);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint dc, int x, int y);
}





