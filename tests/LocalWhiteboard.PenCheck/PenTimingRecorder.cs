using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LocalWhiteboard.Board;
using LocalWhiteboard.Core;

namespace LocalWhiteboard.PenCheck;

internal sealed class PenTimingRecorder : IDisposable
{
    private const double DefaultSmoothing = 0.2;
    private const int MaxSamples = 100_000;
    private const int MaxRecentMessages = 64;
    private const uint Pen = 3;
    private const uint InContact = 4;
    private const uint AddOrUpdatePointer = 0x0245; // WM_POINTERUPDATE
    private const uint BeginPointer = 0x0246; // WM_POINTERDOWN
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly nuint ObserverId = 1;

    private readonly BoardSurface board;
    private readonly nint handle;
    private readonly object context;
    private readonly FieldInfo generation;
    private readonly MethodInfo removeCompleted;
    private readonly FieldInfo gesture;
    private readonly PropertyInfo strokeId;
    private readonly PropertyInfo ink;
    private readonly PropertyInfo points;
    private readonly WindowObserver observer;
    private readonly StylusDownEventHandler onDown;
    private readonly StylusEventHandler onMove;
    private readonly EventHandler onComplete;
    private readonly Queue<PointerMessage> recent = new(MaxRecentMessages);
    private readonly Queue<Submission> pending = new();
    private readonly List<TimingSample> samples = [];
    private readonly PointerInfo[] historyBuffer = new PointerInfo[128];
    private Guid currentStroke;
    private uint currentPointer;
    private int strokes;
    private int lastPointCount;
    private int routedMessages;
    private int unmatchedMessages;
    private int missingTimestamps;
    private int unavailableHistory;
    private long omittedHistorySamples;
    private int droppedAfterLimit;

    internal string PenCapabilities => board.PenCapabilities;

    internal PenTimingRecorder(BoardSurface board, nint handle)
    {
        this.board = board;
        this.handle = handle;
        var media = typeof(CompositionTarget).Assembly.GetType("System.Windows.Media.MediaContext", throwOnError: true)!;
        const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
        context = media.GetMethod("From", statics, [typeof(Dispatcher)])!.Invoke(null, [board.Dispatcher])!;
        generation = media.GetField("_contextRenderID", statics)!;
        var completed = media.GetEvent("RenderComplete", Instance)
            ?? throw new NotSupportedException("This WPF build does not provide the render-completion event for the kit.");
        removeCompleted = completed.GetRemoveMethod(nonPublic: true)!;
        gesture = typeof(BoardSurface).GetField("_gesture", Instance)
            ?? throw new NotSupportedException("This editor does not provide the timing state for the kit.");
        strokeId = gesture.FieldType.GetProperty("StrokeId")!;
        ink = gesture.FieldType.GetProperty("Ink")!;
        points = gesture.FieldType.GetProperty("Samples")!;
        // Resolve the pinned framework and editor hooks before attaching any handlers.
        if (generation is null || removeCompleted is null || strokeId is null || ink is null || points is null)
            throw new NotSupportedException("The editor or WPF build does not provide the timing hooks for this kit.");
        observer = ObservePointer;
        onDown = ObserveStroke;
        onMove = ObserveStroke;
        onComplete = ObserveCommit;
        if (!SetWindowSubclass(handle, observer, ObserverId, 0))
            throw new InvalidOperationException("The native pointer observer could not attach to the editor window.");
        try
        {
            completed.GetAddMethod(nonPublic: true)!.Invoke(context, [onComplete]);
            board.AddHandler(Stylus.StylusDownEvent, onDown, handledEventsToo: true);
            board.AddHandler(Stylus.StylusMoveEvent, onMove, handledEventsToo: true);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private int CurrentGeneration => (int)generation.GetValue(null)!;
    private bool IsDefaultPen => board.Tool == BoardTool.Pen && Math.Abs(board.Smoothing - DefaultSmoothing) < 0.00001;

    private nint ObservePointer(nint window, uint message, nuint wparam, nint lparam, nuint subclassId, nuint data)
    {
        var received = Stopwatch.GetTimestamp();
        if (message is AddOrUpdatePointer or BeginPointer && IsDefaultPen &&
            GetPointerInfo((uint)(wparam & 0xffff), out var packet) &&
            packet.Type == Pen && packet.Target == handle && (packet.Flags & InContact) != 0)
        {
            var timestamps = new List<ulong> { packet.PerformanceCount };
            if (packet.HistoryCount > 1)
            {
                uint count = (uint)historyBuffer.Length;
                var available = GetPointerInfoHistory(packet.Id, ref count, historyBuffer);
                var (readable, omitted) = BoundHistory(packet.HistoryCount, count, historyBuffer.Length, available);
                if (omitted > 0)
                {
                    unavailableHistory++;
                    omittedHistorySamples += omitted;
                }
                for (int i = 1; i < readable; i++)
                {
                    var sample = historyBuffer[i];
                    if (sample.Target == handle && (sample.Flags & InContact) != 0)
                        timestamps.Add(sample.PerformanceCount);
                }
            }
            if (recent.Count == MaxRecentMessages)
                recent.Dequeue();
            recent.Enqueue(new PointerMessage(packet.Id, received, packet.PixelLocation.X, packet.PixelLocation.Y,
                message == BeginPointer, timestamps.ToArray()));
        }
        return DefSubclassProc(window, message, wparam, lparam);
    }

    internal static (int ReadableEntries, uint OmittedSamples) BoundHistory(uint expectedCount, uint reportedCount,
        int capacity, bool available)
    {
        // On success Win32 reports the total history, even if the output buffer was too short.
        var total = available ? Math.Max(expectedCount, reportedCount) : expectedCount;
        var readable = available ? (int)Math.Min(reportedCount, (uint)capacity) : 0;
        // The newest sample is already available from GetPointerInfo, even if history failed.
        var covered = (uint)Math.Max(1, readable);
        return (readable, total > covered ? total - covered : 0);
    }

    private void ObserveStroke(object sender, StylusEventArgs input)
    {
        var routed = Stopwatch.GetTimestamp();
        if (!IsDefaultPen || input.StylusDevice.TabletDevice.Type != TabletDeviceType.Stylus ||
            gesture.GetValue(board) is not { } active || ink.GetValue(active) is not InkData)
            return;
        var id = (Guid)strokeId.GetValue(active)!;
        var pointCount = ((List<InkPoint>)points.GetValue(active)!).Count;
        if (id != currentStroke)
        {
            currentStroke = id;
            currentPointer = 0;
            lastPointCount = 0;
            strokes++;
        }
        if (pointCount <= lastPointCount)
            return;
        lastPointCount = pointCount;
        routedMessages++;
        bool isDown = input.RoutedEvent == Stylus.StylusDownEvent;
        var screen = board.PointToScreen(input.GetPosition(board));
        var candidate = recent.LastOrDefault(packet => !packet.Linked && packet.IsDown == isDown &&
            (currentPointer == 0 || packet.Id == currentPointer) &&
            routed - packet.Received < Stopwatch.Frequency * 2 &&
            Math.Abs(packet.X - screen.X) <= 2 && Math.Abs(packet.Y - screen.Y) <= 2);
        if (candidate is null)
        {
            unmatchedMessages++;
            return;
        }
        candidate.Linked = true;
        currentPointer = candidate.Id;
        if (pending.Count >= MaxSamples || samples.Count >= MaxSamples)
        {
            droppedAfterLimit += candidate.Timestamps.Length;
            return;
        }
        pending.Enqueue(new Submission(candidate, routed, CurrentGeneration));
    }

    private void ObserveCommit(object? sender, EventArgs args)
    {
        var submitted = Stopwatch.GetTimestamp();
        var render = CurrentGeneration;
        while (pending.TryPeek(out var next) && next.Generation < render)
        {
            pending.Dequeue();
            var packet = next.Packet;
            for (int index = 0; index < packet.Timestamps.Length; index++)
            {
                if (samples.Count == MaxSamples)
                {
                    droppedAfterLimit++;
                    continue;
                }
                var timestamp = packet.Timestamps[index];
                var arrival = timestamp is 0 or > long.MaxValue ? (double?)null : Milliseconds(submitted - (long)timestamp);
                if (arrival is null)
                    missingTimestamps++;
                samples.Add(new TimingSample(packet.IsDown && index == 0, index > 0, arrival,
                    Milliseconds(submitted - packet.Received), Milliseconds(submitted - next.Routed)));
            }
        }
    }

    internal TimingReport CreateReport() => new(DefaultSmoothing, strokes, routedMessages, unmatchedMessages,
        pending.Count, missingTimestamps, unavailableHistory, droppedAfterLimit, Stopwatch.Frequency,
        Summarize(samples.Select(sample => sample.PointerToSubmit)),
        Summarize(samples.Where(sample => sample.FirstContact).Select(sample => sample.PointerToSubmit)),
        Summarize(samples.Where(sample => !sample.Coalesced).Select(sample => (double?)sample.WindowToSubmit)),
        samples.ToArray(), omittedHistorySamples);

    private static TimingDistribution? Summarize(IEnumerable<double?> values)
    {
        var sorted = values.OfType<double>().Order().ToArray();
        return sorted.Length == 0 ? null : new TimingDistribution(sorted.Length,
            (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2,
            sorted[(int)Math.Ceiling(sorted.Length * .95) - 1],
            sorted[(int)Math.Ceiling(sorted.Length * .99) - 1], sorted[^1]);
    }

    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    public void Dispose()
    {
        board.RemoveHandler(Stylus.StylusDownEvent, onDown);
        board.RemoveHandler(Stylus.StylusMoveEvent, onMove);
        removeCompleted.Invoke(context, [onComplete]);
        _ = RemoveWindowSubclass(handle, observer, ObserverId);
    }

    private sealed record PointerMessage(uint Id, long Received, int X, int Y, bool IsDown, ulong[] Timestamps)
    {
        internal bool Linked { get; set; }
    }
    private sealed record Submission(PointerMessage Packet, long Routed, int Generation);
    internal sealed record TimingSample(bool FirstContact, bool Coalesced, double? PointerToSubmit, double WindowToSubmit, double RoutedToSubmit);
    internal sealed record TimingDistribution(int Count, double MedianMilliseconds, double P95Milliseconds, double P99Milliseconds, double MaximumMilliseconds);
    internal sealed record TimingReport(double Smoothing, int Strokes, int RoutedMessages, int UnmatchedMessages,
        int PendingMessages, int MissingTimestamps, int UnavailableHistory, int DroppedAfterLimit, long QpcFrequency,
        TimingDistribution? PointerToSubmit, TimingDistribution? FirstContact, TimingDistribution? WindowToSubmit,
        TimingSample[] Samples, long OmittedHistorySamples);

    [StructLayout(LayoutKind.Sequential)]
    private struct PixelPoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        public uint Type;
        public uint Id;
        public uint FrameId;
        public uint Flags;
        public nint SourceDevice;
        public nint Target;
        public PixelPoint PixelLocation;
        public PixelPoint Himetric;
        public PixelPoint PixelRaw;
        public PixelPoint HimetricRaw;
        public uint Time;
        public uint HistoryCount;
        public int InputData;
        public uint KeyStates;
        public ulong PerformanceCount;
        public uint ButtonChangeType;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowObserver(nint window, uint message, nuint wparam, nint lparam, nuint id, nuint data);

    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, WindowObserver callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, WindowObserver callback, nuint id);
    [DllImport("comctl32.dll")]
    private static extern nint DefSubclassProc(nint window, uint message, nuint wparam, nint lparam);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerInfo(uint id, out PointerInfo info);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPointerInfoHistory(uint id, ref uint count, [Out] PointerInfo[] items);
}
