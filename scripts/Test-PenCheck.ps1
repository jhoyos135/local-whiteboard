#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $KitZip,
    [Parameter(Mandatory)] [string] $LogPath,
    [switch] $ReferenceHost
)

$ErrorActionPreference = 'Stop'
if (!$ReferenceHost -and ($env:USERNAME -ne 'WhiteboardTester' -or
    @((Get-NetAdapter -IncludeHidden) | Where-Object { $_.Status -eq 'Up' -and $_.InterfaceDescription -notmatch 'Loopback' }).Count -ne 0)) {
    throw 'Run the pointer check in the dedicated offline Windows guest.'
}
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne [Threading.ApartmentState]::MTA) {
    throw 'Start the test with Windows PowerShell -MTA on an unlocked desktop.'
}

$log = [IO.Path]::GetFullPath($LogPath)
$strokeCount = if ($ReferenceHost) { 24 } else { 2 }
$samplesPerStroke = if ($ReferenceHost) { 32 } else { 7 }
$work = Join-Path ([IO.Path]::GetTempPath()) ('LocalWhiteboard.PenKitSmoke-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($work) | Out-Null
Set-Content -LiteralPath $log -Value "Local Whiteboard pen kit smoke check. Scratch folder $work"

function Write-Proof([string] $Text) {
    Add-Content -LiteralPath $log -Value $Text -Encoding UTF8
    Write-Host $Text
}

Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.IO.Compression.FileSystem
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

public static class PenKitInput
{
    private const uint Pen = 3;
    private const uint InRange = 2;
    private const uint InContact = 4;
    private const uint FirstButton = 16;
    private const uint Down = 0x10000;
    private const uint Update = 0x20000;
    private const uint Up = 0x40000;

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { internal int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { internal uint Size, Tick; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointerInfo
    {
        internal uint Type, Id, Frame, Flags;
        internal IntPtr Device, Target;
        internal Point Pixel, Himetric, RawPixel, RawHimetric;
        internal uint Time, HistoryCount;
        internal int InputData;
        internal uint KeyStates;
        internal ulong PerformanceCount;
        internal uint ButtonChange;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PenInfo
    {
        internal PointerInfo Pointer;
        internal uint Flags, Mask, Pressure, Rotation;
        internal int TiltX, TiltY;
    }

    [StructLayout(LayoutKind.Explicit, Size = 152)]
    private struct PointerTypeInfo
    {
        [FieldOffset(0)] internal uint Type;
        [FieldOffset(8)] internal PenInfo Pen;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateSyntheticPointerDevice(uint type, uint maxCount, uint feedback);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool InjectSyntheticPointerInput(IntPtr device, PointerTypeInfo[] frame, uint count);
    [DllImport("user32.dll")] private static extern void DestroySyntheticPointerDevice(IntPtr device);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput value);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr window, IntPtr dc);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(IntPtr dc, int x, int y);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string name, uint flags, uint access);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period, IntPtr callback, IntPtr argument, bool resume);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

    public static uint IdleSeconds()
    {
        var value = new LastInput { Size = (uint)Marshal.SizeOf(typeof(LastInput)) };
        if (!GetLastInputInfo(ref value))
            throw new InvalidOperationException("The test could not verify desktop idle time.");
        return unchecked((uint)Environment.TickCount - value.Tick) / 1000;
    }

    public static bool IsMarker(IntPtr window, int x, int y)
    {
        if (WindowFromPoint(new Point { X = x, Y = y }) != window) return false;
        var dc = GetDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return false;
        try
        {
            uint rgb = GetPixel(dc, x, y);
            uint red = rgb & 255, green = (rgb >> 8) & 255, blue = (rgb >> 16) & 255;
            return rgb != uint.MaxValue && red >= 216 && green <= 40 && blue >= 145 && blue <= 196;
        }
        finally { ReleaseDC(IntPtr.Zero, dc); }
    }

    public static double[] Draw(IntPtr window, int x, int y, int strokes, int contacts, bool reference)
    {
        // The timer is private to the test. It does not change the desktop's timer settings.
        using (var timer = reference ? CreateWaitableTimerEx(IntPtr.Zero, null, 2, 0x00100002) : null)
        {
            if (timer != null && timer.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
            var device = CreateSyntheticPointerDevice(Pen, 1, 3);
            if (device == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
            var random = new Random(591);
            var elapsed = new double[strokes * (contacts - 1)];
            int interval = 0;
            try
            {
                for (int stroke = 0; stroke < strokes; stroke++)
                {
                    int row = reference ? y - 63 + (stroke * 11) % 126 : y + (stroke * 2 - 1) * 28;
                    int left = x - 50, right = x + 46;
                    Send(device, window, left, row, InRange | Update, 0);
                    Pace(timer, reference ? random.Next(35, 65) : 50);
                    Send(device, window, left, row, InRange | InContact | FirstButton | Down, 200);
                    long previous = Stopwatch.GetTimestamp();
                    int lastY = row;
                    for (int step = 1; step < contacts; step++)
                    {
                        Pace(timer, reference ? random.Next(7, 12) : 50);
                        int column = left + (right - left) * step / (contacts - 1);
                        lastY = row + (int)Math.Round(Math.Sin(step * 0.35 + stroke * 0.7) * 8);
                        Send(device, window, column, lastY, InRange | InContact | FirstButton | Update,
                            (uint)(170 + step % 16 * 45));
                        long current = Stopwatch.GetTimestamp();
                        elapsed[interval++] = (current - previous) * 1000.0 / Stopwatch.Frequency;
                        previous = current;
                    }
                    Pace(timer, reference ? 8 : 50);
                    Send(device, window, right, lastY, InRange | Up, 0);
                    Pace(timer, reference ? 16 : 50);
                    Send(device, window, right, lastY, Update, 0);
                    Pace(timer, reference ? 60 : 50);
                }
            }
            finally { DestroySyntheticPointerDevice(device); }
            return elapsed;
        }
    }

    private static void Pace(SafeWaitHandle timer, int milliseconds)
    {
        if (timer == null)
        {
            Thread.Sleep(milliseconds);
            return;
        }
        long due = -(long)milliseconds * 10000;
        if (!SetWaitableTimer(timer, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (WaitForSingleObject(timer, 2000) != 0)
            throw new InvalidOperationException("The synthetic replay timer did not signal.");
    }

    private static void Send(IntPtr device, IntPtr window, int x, int y, uint flags, uint pressure)
    {
        if (GetForegroundWindow() != window || WindowFromPoint(new Point { X = x, Y = y }) != window)
            throw new InvalidOperationException("The pen input target must be the verified, visible kit window.");
        var pen = new PenInfo
        {
            Pointer = new PointerInfo
            {
                Type = Pen, Id = 1, Flags = flags,
                Pixel = new Point { X = x - GetSystemMetrics(76), Y = y - GetSystemMetrics(77) }
            },
            Mask = 1, Pressure = pressure
        };
        if (!InjectSyntheticPointerInput(device, new[] { new PointerTypeInfo { Type = Pen, Pen = pen } }, 1))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }
}
'@

function Wait-Test([string] $Description, [scriptblock] $Try) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 55) {
        try {
            $value = & $Try
            if ($null -ne $value -and $value -ne $false) { return $value }
        } catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 250
    }
    throw "Timed out waiting for $Description."
}

function Find-Control($Parent, [string] $Name, [int] $Owner, $Scope) {
    $kind = [Windows.Automation.AutomationElement]
    $condition = [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]] @(
        [Windows.Automation.PropertyCondition]::new($kind::NameProperty, $Name),
        [Windows.Automation.PropertyCondition]::new($kind::ProcessIdProperty, $Owner)
    ))
    return $Parent.FindFirst($Scope, $condition)
}

$parent = $null
$child = $null
$exe = $null
try {
    $archive = (Resolve-Path -LiteralPath $KitZip).Path
    Write-Proof "Input kit SHA256 $((Get-FileHash -LiteralPath $archive).Hash)"
    [IO.Compression.ZipFile]::ExtractToDirectory($archive, $work)
    $kit = Get-Content -Raw -LiteralPath (Join-Path $work 'kit-manifest.json') | ConvertFrom-Json
    $before = @(Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Directory -Filter 'LocalWhiteboard.PenCheck.*' | ForEach-Object FullName)
    $exe = Join-Path $work 'App/LocalWhiteboard.PenCheck.exe'
    if ($ReferenceHost -and [PenKitInput]::IdleSeconds() -lt 60) {
        throw 'The reference desktop is active. The host run requires a currently idle input session.'
    }
    $root = [Windows.Automation.AutomationElement]::RootElement
    $children = [Windows.Automation.TreeScope]::Children
    $descendants = [Windows.Automation.TreeScope]::Descendants
    $title = 'Reference workload notebook {0} Local Whiteboard' -f [char]0x2014
    $parent = Start-Process -FilePath $exe -PassThru -WorkingDirectory (Split-Path -Parent $exe)
    $opened = Wait-Test 'the release editor and reference notebook' {
        $direct = Find-Control $root $title $parent.Id $children
        if ($null -ne $direct) { return @{ Window=$direct; Id=$parent.Id } }
        if ($parent.HasExited) { throw "The kit exited with code $($parent.ExitCode) before opening the reference notebook." }
        # Older kits started a second copy of the same executable.
        $active = Get-CimInstance Win32_Process -Filter "ParentProcessId=$($parent.Id) AND Name='LocalWhiteboard.PenCheck.exe'"
        if ($null -ne $active -and $active.ExecutablePath -eq $exe) {
            $legacy = Find-Control $root $title $active.ProcessId $children
            if ($null -ne $legacy) { return @{ Window=$legacy; Id=$active.ProcessId } }
        }
    }
    $window = $opened.Window
    $ownerId = $opened.Id
    if ($ownerId -ne $parent.Id) {
        $child = Get-Process -Id $ownerId
        [void]$child.Handle
    }
    $testRun = Wait-Test 'the isolated kit library lock' {
        foreach ($directory in Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Directory -Filter 'LocalWhiteboard.PenCheck.*') {
            if ($directory.FullName -notin $before -and
                (Test-Path -LiteralPath (Join-Path $directory.FullName 'Data/app.lock'))) { return $directory.FullName }
        }
    }
    Write-Proof "Editor PID $ownerId. Launcher PID $($parent.Id). Isolated library $testRun."
    $surface = Wait-Test 'the drawing surface' { Find-Control $window 'Drawing surface' $ownerId $descendants }
    Wait-Test 'the loaded reference page' { Find-Control $window '1. Reference page' $ownerId $descendants } | Out-Null
    $surface.SetFocus()
    $bounds = $surface.Current.BoundingRectangle
    $handle = [IntPtr] $window.Current.NativeWindowHandle
    $centerX = [int]($bounds.Left + $bounds.Width / 2)
    $centerY = [int]($bounds.Top + $bounds.Height / 2)
    Wait-Test 'the rendered embedded image in the reference page' { [PenKitInput]::IsMarker($handle, $centerX, $centerY) } | Out-Null
    Start-Sleep -Milliseconds 600
    Write-Proof "Rendered reference page. Window DPI $([PenKitInput]::GetDpiForWindow($handle))."
    $intervals = [PenKitInput]::Draw($handle, $centerX, $centerY, $strokeCount, $samplesPerStroke, [bool] $ReferenceHost)
    $intervalSummary = $intervals | Measure-Object -Minimum -Maximum -Average
    Write-Proof ('Injected {0} strokes with {1} contacts each. Update intervals in ms: min {2:N2}, mean {3:N2}, max {4:N2}.' -f
        $strokeCount,$samplesPerStroke,$intervalSummary.Minimum,$intervalSummary.Average,$intervalSummary.Maximum)
    ConvertTo-Json -InputObject $intervals -Compress | Set-Content -LiteralPath "$log.intervals.json"
    Wait-Test 'the committed injected strokes' { Find-Control $window 'Saved locally' $ownerId $descendants } | Out-Null
    Write-Proof 'The isolated editor accepted the synthetic strokes and reached Saved locally.'
    $window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    $prompt = Wait-Test 'the kit completion message' { Find-Control $root 'Local Whiteboard pen check' $parent.Id $children }
    if ($null -ne $child -and (!$child.WaitForExit(5000) -or ($null -ne $child.ExitCode -and $child.ExitCode -ne 0))) {
        throw 'The separate editor process did not close cleanly.'
    }
    $report = Wait-Test 'the pen timing report' {
        $file = Join-Path $testRun 'pen-timing.json'
        if (Test-Path -LiteralPath $file) { $file }
    }
    $record = Get-Content -Raw -LiteralPath $report | ConvertFrom-Json
    $timing = $record.Timing
    Write-Proof "Scratch timing report $report"
    Write-Proof (Get-Content -Raw -LiteralPath $report)
    if ($record.Binaries.LocalWhiteboard -ne $kit.BinariesSha256.'LocalWhiteboard.dll' -or
        $record.Binaries.PresentationCore -ne $kit.BinariesSha256.'PresentationCore.dll' -or
        $record.ReferenceNotebookSha256 -ne $kit.ReferenceNotebookDatabaseSha256 -or
        $timing.Strokes -ne $strokeCount -or $timing.FirstContact.Count -ne $strokeCount -or
        $timing.PointerToSubmit.Count -ne ($strokeCount * $samplesPerStroke) -or
        $timing.UnmatchedMessages -ne 0 -or $timing.PendingMessages -ne 0 -or $timing.MissingTimestamps -ne 0 -or
        $timing.UnavailableHistory -ne 0 -or $timing.OmittedHistorySamples -gt 0 -or $timing.DroppedAfterLimit -ne 0) {
        throw "The kit report did not match the exact fixture or native submissions. Report $report"
    }
    $prompt.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    if (!$parent.WaitForExit(10000) -or $parent.ExitCode -ne 0) { throw 'The kit launcher did not close cleanly.' }
    Write-Proof "PASS exact $($record.ApplicationVersion) kit loaded the reference notebook and recorded $($timing.PointerToSubmit.Count) synthetic contact samples across $strokeCount strokes."
    Write-Proof 'RESULT PASS'
} catch {
    Write-Proof "RESULT FAIL: $($_.Exception.Message)"
    Write-Proof $_.ScriptStackTrace
    throw
} finally {
    if ($null -eq $child -and $null -ne $parent -and $null -ne $exe -and !$parent.HasExited) {
        $filter = "ParentProcessId=$($parent.Id) AND Name='LocalWhiteboard.PenCheck.exe'"
        $legacyOwner = Get-CimInstance Win32_Process -Filter $filter -ErrorAction SilentlyContinue
        if ($null -ne $legacyOwner -and $legacyOwner.ExecutablePath -eq $exe) {
            $child = Get-Process -Id $legacyOwner.ProcessId -ErrorAction SilentlyContinue
        }
    }
    foreach ($process in @($child, $parent)) {
        if ($null -ne $process) {
            if (!$process.HasExited) { $process.Kill() }
            $process.Dispose()
        }
    }
}
