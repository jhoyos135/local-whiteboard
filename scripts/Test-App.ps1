#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $Executable,
    [switch] $MouseInk,
    [switch] $ClipboardChecks,
    [switch] $ClipboardOnly,
    [string] $RecoveryFixture,
    [switch] $RecoveryOnly,
    [string] $SaveFailureFixture,
    [string] $StorageChecks
)

$ErrorActionPreference = 'Stop'
if ($RecoveryOnly -and !$RecoveryFixture) {
    throw 'Specify -RecoveryFixture with -RecoveryOnly.'
}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing.Common
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne [Threading.ApartmentState]::MTA) {
    throw 'Run this smoke check from a PowerShell 7 MTA process: pwsh -MTA -File scripts/Test-App.ps1 -Executable <path>.'
}

Add-Type -Path (Join-Path $PSScriptRoot 'Test-NativeFileDialog.cs')
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class NativeTestMouse
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, uint x, uint y, uint data, UIntPtr extra);

    private static bool Owned(IntPtr window, uint process)
    {
        return window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint found) != 0 && found == process;
    }

    public static void Draw(uint process, int x, int y)
    {
        Point[] points = [
            new Point { X = x - 54, Y = y - 58 }, new Point { X = x - 30, Y = y - 72 },
            new Point { X = x - 5, Y = y - 57 }, new Point { X = x + 20, Y = y - 70 },
            new Point { X = x + 48, Y = y - 54 }
        ];
        foreach (var point in points)
            Guard(point, process);
        GetCursorPos(out var previous);
        if (!SetCursorPos(points[0].X, points[0].Y))
            throw new InvalidOperationException("The Windows test cursor could not move to the drawing surface.");
        Guard(points[0], process);
        mouse_event(2, 0, 0, 0, UIntPtr.Zero);
        try
        {
            foreach (var point in points)
            {
                Guard(point, process);
                if (!SetCursorPos(point.X, point.Y))
                    throw new InvalidOperationException("The Windows test cursor could not finish the stroke.");
                System.Threading.Thread.Sleep(18);
            }
        }
        finally
        {
            mouse_event(4, 0, 0, 0, UIntPtr.Zero);
            if (Owned(GetForegroundWindow(), process))
                SetCursorPos(previous.X, previous.Y);
        }
    }

    private static void Guard(Point point, uint process)
    {
        if (!Owned(GetForegroundWindow(), process) || !Owned(WindowFromPoint(point), process))
            throw new InvalidOperationException("The isolated test app needs to be in front for mouse replay.");
    }
}

public static class NativeTestClipboard
{
    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();
}
'@

$appPath = (Resolve-Path -LiteralPath $Executable).Path
$testRoot = Join-Path ([IO.Path]::GetTempPath()) ('LocalWhiteboard.AppChecks-' + [Guid]::NewGuid().ToString('N'))
$exports = Join-Path $testRoot 'exports'
$libraryRoot = Join-Path $testRoot 'data'
$title = 'UI automation notebook'
$pageName = 'UI automation page'
$desktop = [Windows.Automation.AutomationElement]::RootElement
$descendants = [Windows.Automation.TreeScope]::Descendants
$children = [Windows.Automation.TreeScope]::Children
$script:app = $null

function Wait-ForResult([string] $Description, [scriptblock] $Query, [int] $Seconds = 15) {
    Write-Verbose "Waiting for $Description"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $Seconds) {
        try {
            $result = & $Query
            if ($null -ne $result -and $result -ne $false) {
                return $result
            }
        } catch [Windows.Automation.ElementNotAvailableException] {
            # WPF can rebuild an automation peer while updating a list or window.
        }
        Start-Sleep -Milliseconds 75
    }
    throw "Timed out waiting for $Description. Test data is in $testRoot."
}

function Get-UiCondition([string] $Name = '', [Windows.Automation.ControlType] $Type = $null,
    [string] $AutomationId = '') {
    $properties = [Windows.Automation.AutomationElement]
    $conditions = [Collections.Generic.List[Windows.Automation.Condition]]::new()
    $conditions.Add([Windows.Automation.PropertyCondition]::new($properties::ProcessIdProperty, $script:app.Id))
    if ($Name) {
        $conditions.Add([Windows.Automation.PropertyCondition]::new($properties::NameProperty, $Name))
    }
    if ($null -ne $Type) {
        $conditions.Add([Windows.Automation.PropertyCondition]::new($properties::ControlTypeProperty, $Type))
    }
    if ($AutomationId) {
        $conditions.Add([Windows.Automation.PropertyCondition]::new($properties::AutomationIdProperty, $AutomationId))
    }
    if ($conditions.Count -eq 1) {
        return $conditions[0]
    }
    return [Windows.Automation.AndCondition]::new($conditions.ToArray())
}

function Get-Window([string] $Name) {
    $condition = Get-UiCondition -Name $Name -Type ([Windows.Automation.ControlType]::Window)
    Wait-ForResult "window '$Name'" {
        $result = $desktop.FindFirst($children, $condition)
        if ($null -ne $result) {
            return $result
        }
        foreach ($window in $desktop.FindAll($children, (Get-UiCondition -Type ([Windows.Automation.ControlType]::Window)))) {
            $result = $window.FindFirst($descendants, $condition)
            if ($null -ne $result) {
                return $result
            }
        }
    }
}

function Get-LibraryWindow {
    Wait-ForResult 'application library window' {
        $script:app.Refresh()
        if ($script:app.MainWindowTitle -eq 'Local Whiteboard' -and $script:app.MainWindowHandle -ne [IntPtr]::Zero) {
            [Windows.Automation.AutomationElement]::FromHandle($script:app.MainWindowHandle)
        }
    }
}

function Get-UiElement([Windows.Automation.AutomationElement] $Parent, [string] $Name = '',
    [Windows.Automation.ControlType] $Type = $null, [string] $AutomationId = '') {
    $condition = Get-UiCondition -Name $Name -Type $Type -AutomationId $AutomationId
    Wait-ForResult "control '$Name' (id '$AutomationId')" { $Parent.FindFirst($descendants, $condition) }
}

function Invoke-Ui([Windows.Automation.AutomationElement] $Control) {
    $pattern = $Control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern)
    $pattern.Invoke()
}

function Set-UiText([Windows.Automation.AutomationElement] $Control, [string] $Value) {
    $pattern = $Control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($Value)
    if ($pattern.Current.Value -ne $Value) {
        throw "The accessible text value did not update for '$($Control.Current.Name)'."
    }
}

function Send-UiKey([Windows.Automation.AutomationElement] $Control, [string] $Key) {
    $Control.SetFocus()
    Wait-ForResult "keyboard focus on '$($Control.Current.Name)'" { $Control.Current.HasKeyboardFocus } | Out-Null
    $focused = [Windows.Automation.AutomationElement]::FocusedElement
    if ($null -eq $focused -or $focused.Current.ProcessId -ne $script:app.Id) {
        throw 'The test application must have keyboard focus before sending a navigation key.'
    }
    [Windows.Forms.SendKeys]::SendWait($Key)
}

function Select-ChoiceByKey([Windows.Automation.AutomationElement] $Control, [string] $Key,
    [string] $ExpectedValue) {
    Send-UiKey $Control $Key
    $pattern = $Control.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern)
    Wait-ForResult "choice '$ExpectedValue'" {
        @($pattern.Current.GetSelection() | Where-Object { $_.Current.Name -eq $ExpectedValue }).Count -gt 0
    } | Out-Null
}

function Invoke-Menu([Windows.Automation.AutomationElement] $Parent, [string] $Menu, [string] $Action) {
    $type = [Windows.Automation.ControlType]::MenuItem
    $item = Get-UiElement $Parent -Name $Menu -Type $type
    $item.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $condition = Get-UiCondition -Name $Action -Type $type
    $command = Wait-ForResult "menu command '$Menu > $Action'" {
        $found = $item.FindFirst($descendants, $condition)
        if ($null -eq $found) {
            $found = $desktop.FindFirst($descendants, $condition)
        }
        if ($null -ne $found -and -not $found.Current.IsOffscreen) {
            $found
        }
    }
    Invoke-Ui $command
}

function Wait-Saved([Windows.Automation.AutomationElement] $Window) {
    $condition = Get-UiCondition -AutomationId 'SaveStatus' -Type ([Windows.Automation.ControlType]::Text)
    Wait-ForResult 'accessible locally saved status' {
        $status = $Window.FindFirst($descendants, $condition)
        if ($null -ne $status -and $status.Current.Name -match 'Saved locally') {
            $status.Current.Name
        }
    } | Out-Null
}

function Start-TestApp {
    $start = [Diagnostics.ProcessStartInfo]::new($appPath)
    $start.WorkingDirectory = Split-Path -Parent $appPath
    $start.ArgumentList.Add('--data-root')
    $start.ArgumentList.Add($libraryRoot)
    $script:app = [Diagnostics.Process]::Start($start)
    Write-Verbose "Started test application process $($script:app.Id) with data in $libraryRoot"
}

function Stop-TestApp([Windows.Automation.AutomationElement] $Window) {
    $Window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    if (-not $script:app.WaitForExit(15000)) {
        throw 'The application did not close after flushing its saves.'
    }
    if ($script:app.ExitCode -ne 0) {
        throw "The application exited with code $($script:app.ExitCode)."
    }
}

function Complete-FileDialog([string] $Path, [string] $Caption, [switch] $Open) {
    $attempt = @{ Detail = 'Native discovery has not started.' }
    try {
        Wait-ForResult "the '$Caption' file dialog for '$Path'" {
            $detail = ''
            $completed = [LocalWhiteboardNativeFileDialog]::TryComplete([uint32]$script:app.Id, $Caption, $Path, [ref]$detail)
            $attempt.Detail = $detail
            $completed
        } | Out-Null
    } catch {
        throw ('{0} Native dialog check: {1}' -f $_.Exception.Message, $attempt.Detail)
    }
    if ($Open) {
        return
    }
    Wait-ForResult "the completed output '$Path'" {
        if (Test-Path -LiteralPath $Path -PathType Leaf) {
            (Get-Item -LiteralPath $Path).Length -gt 0
        }
    } | Out-Null
}

function New-TestImage([string] $Path, [switch] $Jpeg) {
    $image = [Drawing.Bitmap]::new(80, 60, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    $graphics = [Drawing.Graphics]::FromImage($image)
    try {
        if ($Jpeg) {
            $graphics.Clear([Drawing.Color]::FromArgb(247, 204, 32))
            $image.Save($Path, [Drawing.Imaging.ImageFormat]::Jpeg)
        } else {
            $graphics.Clear([Drawing.Color]::Transparent)
            $graphics.FillRectangle([Drawing.Brushes]::Red, 12, 12, 56, 36)
            $image.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
        }
    } finally {
        $graphics.Dispose()
        $image.Dispose()
    }
}

function Test-ImageRendered([string] $Path) {
    $image = [Drawing.Bitmap]::new($Path)
    try {
        $redPng = $false
        $yellowJpeg = $false
        for ($x = 0; $x -lt $image.Width; $x += 12) {
            for ($y = 0; $y -lt $image.Height; $y += 12) {
                $pixel = $image.GetPixel($x, $y)
                if ($pixel.R -ge 225 -and $pixel.G -le 45 -and $pixel.B -le 45) {
                    $redPng = $true
                }
                if ($pixel.R -ge 230 -and $pixel.G -ge 155 -and $pixel.G -le 225 -and $pixel.B -le 65) {
                    $yellowJpeg = $true
                }
                if ($redPng -and $yellowJpeg) {
                    return
                }
            }
        }
        throw 'The embedded PNG or JPEG did not appear in the page render.'
    } finally {
        $image.Dispose()
    }
}

function Test-InkRendered([string] $Path) {
    $image = [Drawing.Bitmap]::new($Path)
    try {
        for ($x = [int]($image.Width / 4); $x -lt 3 * $image.Width / 4; $x += 2) {
            for ($y = [int]($image.Height / 4); $y -lt $image.Height / 2; $y += 2) {
                $pixel = $image.GetPixel($x, $y)
                if ($pixel.R -lt 100 -and $pixel.G -lt 100 -and $pixel.B -lt 100) {
                    return
                }
            }
        }
        throw 'The mouse stroke above the other objects was absent from the rendered PNG.'
    } finally {
        $image.Dispose()
    }
}

function Resolve-TestFixture([string] $Path) {
    $resolved = (Resolve-Path -LiteralPath $Path).Path
    $temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd('\', '/') + '\'
    if (!$resolved.StartsWith($temp, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Use a disposable fixture prepared by the storage checks under the Windows temporary directory.'
    }
    return $resolved
}

function Export-TestPng([Windows.Automation.AutomationElement] $Window, [string] $Path, [switch] $SelectedTransparent) {
    Invoke-Menu $Window 'File' 'Export PNG…'
    $options = Get-Window 'Export page as PNG'
    $choice = [Windows.Automation.ControlType]::ComboBox
    $resolution = Get-UiElement $options -Name 'Resolution' -Type $choice
    Select-ChoiceByKey $resolution '{HOME}' '96 DPI'
    if ($SelectedTransparent) {
        Select-ChoiceByKey (Get-UiElement $options -Name 'Background' -Type $choice) '{END}' 'Transparent paper'
        Select-ChoiceByKey (Get-UiElement $options -Name 'Area' -Type $choice) '{END}' 'Selected region'
    }
    Invoke-Ui (Get-UiElement $options -Name 'Choose file' -Type ([Windows.Automation.ControlType]::Button))
    Complete-FileDialog $Path 'Save PNG'
    $data = [IO.File]::ReadAllBytes($Path)
    if ($data.Length -lt 24 -or [Convert]::ToHexString([byte[]]$data[0..7]) -ne '89504E470D0A1A0A') {
        throw 'The PNG export has an invalid file signature.'
    }
    $width = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($data, 16))
    $height = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($data, 20))
    if ($SelectedTransparent) {
        if ($width -lt 160 -or $width -gt 165 -or $height -lt 90 -or $height -gt 95) {
            throw "The exported region measured ${width}x${height}; expected the 160x90 rectangle with its outline."
        }
        $image = [Drawing.Bitmap]::new($Path)
        try {
            $middleX = [int]($width / 2)
            $middleY = [int]($height / 2)
            $outline = @(0..3 | ForEach-Object { $image.GetPixel($middleX, $_) } | Where-Object {
                $_.A -ge 230 -and $_.R -lt 90 -and $_.G -lt 90 -and $_.B -lt 90
            })
            $clear = @(0..3 | ForEach-Object { $image.GetPixel($middleX + $_, $middleY + $_) } | Where-Object { $_.A -eq 0 })
            if ($outline.Count -eq 0 -or $clear.Count -eq 0) {
                throw 'The selected PNG lost the black outline or transparent interior.'
            }
        } finally {
            $image.Dispose()
        }
        return
    }
    if ($width -ne 816 -or $height -ne 1056) {
        throw "Letter export at 96 DPI measured ${width}x${height} instead of 816x1056."
    }
}

function Add-ClipboardTestText([Windows.Automation.AutomationElement] $Window, [string] $Value) {
    Invoke-Menu $Window 'Insert' 'Text box…'
    $dialog = Get-Window 'Insert text box'
    Set-UiText (Get-UiElement $dialog -Name 'Text' -Type $edit) $Value
    Invoke-Ui (Get-UiElement $dialog -Name 'Insert' -Type $button)
    Wait-Saved $Window
}

function Test-LockedClipboard {
    $libraryRoot = Join-Path $testRoot 'clipboard-data'
    $clipboardTitle = 'Clipboard verification notebook'
    $sentinel = 'The unlocked clipboard entry'
    Start-TestApp
    $window = Get-LibraryWindow
    Invoke-Ui (Get-UiElement $window -Name '+ New notebook' -Type $button)
    $dialog = Get-Window 'New notebook'
    Set-UiText (Get-UiElement $dialog -Name 'Notebook title' -Type $edit) $clipboardTitle
    Invoke-Ui (Get-UiElement $dialog -Name 'Create' -Type $button)
    $window = Get-Window "$clipboardTitle — Local Whiteboard"
    Wait-Saved $window

    Add-ClipboardTestText $window 'A locked object that must stay out of Cut'
    Invoke-Menu $window 'Edit' 'Toggle lock'
    Wait-Saved $window
    Add-ClipboardTestText $window $sentinel
    $surface = Get-UiElement $window -Name 'Drawing surface'
    $oldSequence = [NativeTestClipboard]::GetClipboardSequenceNumber()
    Send-UiKey $surface '^c'
    Wait-ForResult 'clipboard write for the unlocked text object' {
        [NativeTestClipboard]::GetClipboardSequenceNumber() -ne $oldSequence
    } | Out-Null

    Send-UiKey $surface '{ESC}'
    Send-UiKey $surface '^{RIGHT}'
    Get-UiElement $window -Name '1 selected' | Out-Null
    $unlockedSequence = [NativeTestClipboard]::GetClipboardSequenceNumber()
    Send-UiKey $surface '^x'
    Start-Sleep -Milliseconds 300
    if ([NativeTestClipboard]::GetClipboardSequenceNumber() -ne $unlockedSequence) {
        throw 'Cut changed the clipboard while only a locked object was selected.'
    }

    Send-UiKey $surface '^v'
    $allObjects = Get-UiCondition -Name '3 selected'
    Wait-ForResult 'the retained object and both unlocked objects after Paste' {
        if ($null -ne $window.FindFirst($descendants, $allObjects)) { return $true }
        Send-UiKey $surface '^a'
        return $false
    } | Out-Null
    Wait-Saved $window
    Send-UiKey $surface '^x'
    Get-UiElement $window -Name '1 selected' | Out-Null
    Wait-Saved $window
    Send-UiKey $surface '^v'
    Get-UiElement $window -Name '2 selected' | Out-Null
    Wait-Saved $window
    Send-UiKey $surface '^a'
    Get-UiElement $window -Name '3 selected' | Out-Null
    Stop-TestApp $window
    Write-Host 'PASS Keyboard clipboard routing: locked items were retained and excluded from mixed Cut/Paste'
}

function Submit-NativeMessageBox([string] $Caption, [string] $Message, [int] $ButtonId) {
    $attempt = @{ Detail = 'Native discovery has not started.' }
    try {
        Wait-ForResult "message box '$Caption' with native button $ButtonId" {
            $detail = ''
            $ready = [LocalWhiteboardNativeFileDialog]::TryClickMessageBox([uint32]$script:app.Id, $Caption, $Message, $ButtonId, [ref]$detail)
            $attempt.Detail = $detail
            $ready
        } | Out-Null
    } catch {
        throw "$($_.Exception.Message) $($attempt.Detail)"
    }
    Write-Host $attempt.Detail
}

function Test-DamagedRecovery([string] $Fixture) {
    $libraryRoot = Resolve-TestFixture $Fixture
    $button = [Windows.Automation.ControlType]::Button
    Start-TestApp
    $window = Get-LibraryWindow
    $entry = Get-UiElement $window -Name 'UI checkpoint recovery' -Type ([Windows.Automation.ControlType]::ListItem)
    $entry.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-Ui (Get-UiElement $window -Name 'Open selected' -Type $button)
    Submit-NativeMessageBox 'Recover unfinished ink' 'Some recovery records are damaged.' 6
    $window = Get-Window 'UI checkpoint recovery — Local Whiteboard'
    $preservation = Join-Path $libraryRoot 'Recovery'
    Wait-ForResult 'original notebook diagnostic copy' {
        (Test-Path -LiteralPath $preservation) -and
            @(Get-ChildItem -LiteralPath $preservation -Recurse -File -Filter 'READ-ME.txt').Count -gt 0
    } | Out-Null
    $surface = Get-UiElement $window -Name 'Drawing surface'
    Wait-ForResult 'recovered page available for editing' { $surface.Current.IsEnabled } | Out-Null
    Wait-Saved $window
    $recovered = Join-Path $exports 'After-damaged-recovery.png'
    Export-TestPng $window $recovered
    Stop-TestApp $window
    Start-TestApp
    $window = Get-Window 'UI checkpoint recovery — Local Whiteboard'
    Submit-NativeMessageBox 'Unfinished ink' 'contain no usable strokes' 1
    Wait-Saved $window
    $second = Join-Path $exports 'After-damaged-recovery-reopened.png'
    Export-TestPng $window $second
    if ((Get-FileHash -LiteralPath $recovered).Hash -ne (Get-FileHash -LiteralPath $second).Hash) {
        throw 'The recovered page changed on the second reopen.'
    }
    $surface = Get-UiElement $window -Name 'Drawing surface'
    Send-UiKey $surface '^a'
    $null = Get-UiElement $window -Name '3 selected'
    Send-UiKey $surface '{DELETE}'
    Wait-Saved $window
    $erased = Join-Path $exports 'After-erasing-recovered-ink.png'
    Export-TestPng $window $erased
    if ((Get-FileHash -LiteralPath $erased).Hash -eq (Get-FileHash -LiteralPath $recovered).Hash) {
        throw 'Deleting the recovered ink did not change the saved page.'
    }
    Stop-TestApp $window
    Start-TestApp
    $window = Get-Window 'UI checkpoint recovery — Local Whiteboard'
    Submit-NativeMessageBox 'Unfinished ink' 'contain no usable strokes' 1
    Wait-Saved $window
    $erasedReopened = Join-Path $exports 'After-erasing-recovered-ink-reopened.png'
    Export-TestPng $window $erasedReopened
    if ((Get-FileHash -LiteralPath $erased).Hash -ne (Get-FileHash -LiteralPath $erasedReopened).Hash) {
        throw 'The erased page changed on reopening.'
    }
    Stop-TestApp $window
    Write-Host 'PASS Damaged-checkpoint warning, diagnostic preservation, ink recovery, and stable reopen after deletion'
}

New-Item -Path $exports -ItemType Directory -Force | Out-Null
try {
    $button = [Windows.Automation.ControlType]::Button
    $edit = [Windows.Automation.ControlType]::Edit
    if ($RecoveryOnly) {
        Test-DamagedRecovery $RecoveryFixture
        Write-Host "Recovery smoke checks finished. Evidence: $testRoot"
        return
    }
    if ($ClipboardOnly) {
        Test-LockedClipboard
        Write-Host "Clipboard smoke checks finished. Evidence and test data: $testRoot"
        return
    }
    $startup = [Diagnostics.Stopwatch]::StartNew()
    Start-TestApp
    $window = Get-LibraryWindow
    $search = Get-UiElement $window -Name 'Search notebook titles' -Type $edit
    $startup.Stop()
    Write-Host ('Packaged launch to accessible library search: {0:0} ms with an empty library.' -f $startup.Elapsed.TotalMilliseconds)
    $search.SetFocus()
    Wait-ForResult 'keyboard focus on search' { $search.Current.HasKeyboardFocus } | Out-Null
    Invoke-Ui (Get-UiElement $window -Name '+ New notebook' -Type $button)
    $newNotebook = Get-Window 'New notebook'
    Set-UiText (Get-UiElement $newNotebook -Name 'Notebook title' -Type $edit) $title
    Invoke-Ui (Get-UiElement $newNotebook -Name 'Create' -Type $button)
    $window = Get-Window "$title — Local Whiteboard"
    Wait-Saved $window
    Write-Host 'PASS Notebook creation, accessible search focus, and save status'

    Invoke-Ui (Get-UiElement $window -Name 'Add page' -Type $button)
    $addPage = Get-Window 'Add page'
    Set-UiText (Get-UiElement $addPage -Name 'Page title' -Type $edit) $pageName
    $background = Get-UiElement $addPage -Name 'Background' -Type ([Windows.Automation.ControlType]::ComboBox)
    Select-ChoiceByKey $background '{END}' 'Dotted'
    Invoke-Ui (Get-UiElement $addPage -Name 'Apply' -Type $button)
    Get-UiElement $window -Name "2. $pageName" -Type ([Windows.Automation.ControlType]::ListItem) | Out-Null
    Wait-Saved $window

    Invoke-Menu $window 'Insert' 'Shape…'
    $shape = Get-Window 'Insert shape'
    Invoke-Ui (Get-UiElement $shape -Name 'Insert' -Type $button)
    Get-UiElement $window -Name '1 selected' | Out-Null
    Wait-Saved $window
    Export-TestPng $window (Join-Path $exports 'Selected-region.png') -SelectedTransparent
    Write-Host 'PASS Selected-region PNG cropped to the shape and preserved transparent paper'
    Invoke-Menu $window 'Insert' 'Text box…'
    $text = Get-Window 'Insert text box'
    Set-UiText (Get-UiElement $text -Name 'Text' -Type $edit) 'Editable application test'
    Invoke-Ui (Get-UiElement $text -Name 'Insert' -Type $button)
    Wait-Saved $window
    Invoke-Ui (Get-UiElement $window -Name 'Undo' -Type $button)
    Wait-Saved $window
    Invoke-Ui (Get-UiElement $window -Name 'Redo' -Type $button)
    Wait-Saved $window
    Write-Host 'PASS Page creation, accessible menus, object editing, undo, and redo'

    if ($MouseInk) {
        $board = Get-UiElement $window -Name 'Drawing surface'
        $board.SetFocus()
        Wait-ForResult 'keyboard focus on the writing surface' { $board.Current.HasKeyboardFocus } | Out-Null
        $area = $board.Current.BoundingRectangle
        [NativeTestMouse]::Draw([uint32]$script:app.Id, [int]($area.Left + $area.Width / 2), [int]($area.Top + $area.Height / 2))
        Wait-Saved $window
    }

    $imagePath = Join-Path $testRoot 'Input-image.png'
    New-TestImage $imagePath
    Invoke-Menu $window 'Insert' 'Image…'
    Complete-FileDialog $imagePath 'Insert PNG or JPEG images' -Open
    Get-UiElement $window -Name '1 selected' | Out-Null
    Wait-Saved $window
    Move-Item -LiteralPath $imagePath -Destination (Join-Path $testRoot 'Original-image-moved.png')

    $jpegPath = Join-Path $testRoot 'Input-image.jpg'
    New-TestImage $jpegPath -Jpeg
    Invoke-Menu $window 'Insert' 'Image…'
    Complete-FileDialog $jpegPath 'Insert PNG or JPEG images' -Open
    Get-UiElement $window -Name '1 selected' | Out-Null
    Wait-Saved $window
    $board = Get-UiElement $window -Name 'Drawing surface'
    Send-UiKey $board '{ESC}'
    $selection = Get-UiCondition -Name '1 selected'
    Wait-ForResult 'selection cleared' { $null -eq $window.FindFirst($descendants, $selection) } | Out-Null
    Send-UiKey $board '^{LEFT}'
    Get-UiElement $window -Name '1 selected' | Out-Null
    Send-UiKey $board '+({RIGHT 10})'
    Wait-Saved $window
    Move-Item -LiteralPath $jpegPath -Destination (Join-Path $testRoot 'Original-image-moved.jpg')

    Invoke-Menu $window 'File' 'Export editable notebook…'
    $notebookFile = Join-Path $exports 'Snapshot.lwb'
    Complete-FileDialog $notebookFile 'Export editable notebook'
    $signature = [Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($notebookFile), 0, 16)
    if ($signature.TrimEnd([char]0) -ne 'SQLite format 3') {
        throw 'The exported editable notebook has an unexpected file signature.'
    }
    $firstPng = Join-Path $exports 'Page-before.png'
    Export-TestPng $window $firstPng
    Test-ImageRendered $firstPng
    if ($MouseInk) {
        Test-InkRendered $firstPng
        Write-Host 'PASS Packaged application Windows mouse input and persisted ink rendering'
    }
    Invoke-Menu $window 'File' 'Print preview…'
    $preview = Get-Window 'Print preview'
    Get-UiElement $preview -Name 'Print…' -Type $button | Out-Null
    Invoke-Ui (Get-UiElement $preview -Name 'Cancel' -Type $button)
    Write-Host 'PASS Embedded PNG and JPEG, keyboard selection and movement, notebook export, and print preview'

    Stop-TestApp $window
    Start-TestApp
    $window = Get-Window "$title — Local Whiteboard"
    $page = Get-UiElement $window -Name "2. $pageName" -Type ([Windows.Automation.ControlType]::ListItem)
    if (-not $page.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected) {
        throw 'The last page selection was not restored on reopen.'
    }
    Wait-Saved $window
    $reopenedPng = Join-Path $exports 'Page-reopened.png'
    Export-TestPng $window $reopenedPng
    if ((Get-FileHash -LiteralPath $firstPng).Hash -ne (Get-FileHash -LiteralPath $reopenedPng).Hash) {
        throw 'The rendered PNG differed after the application reopened.'
    }
    Stop-TestApp $window
    Write-Host 'PASS Reopen notebook, restore its last page, and reproduce the same PNG'

    $libraryRoot = Join-Path $testRoot 'imported-data'
    Start-TestApp
    $window = Get-LibraryWindow
    Invoke-Ui (Get-UiElement $window -Name 'Import notebook' -Type $button)
    Complete-FileDialog $notebookFile 'Import an editable notebook' -Open
    $window = Get-Window "$title — Local Whiteboard"
    Wait-Saved $window
    $importedPng = Join-Path $exports 'Page-imported.png'
    Export-TestPng $window $importedPng
    if ((Get-FileHash -LiteralPath $firstPng).Hash -ne (Get-FileHash -LiteralPath $importedPng).Hash) {
        throw 'Importing the editable snapshot into another library changed the rendered page.'
    }
    Invoke-Menu $window 'Insert' 'Text box…'
    $importedText = Get-Window 'Insert text box'
    Set-UiText (Get-UiElement $importedText -Name 'Text' -Type $edit) 'Continued editing after portable import'
    Invoke-Ui (Get-UiElement $importedText -Name 'Insert' -Type $button)
    Wait-Saved $window
    $editedPng = Join-Path $exports 'Page-imported-edited.png'
    Export-TestPng $window $editedPng
    if ((Get-FileHash -LiteralPath $firstPng).Hash -eq (Get-FileHash -LiteralPath $editedPng).Hash) {
        throw 'Continuing to edit the imported notebook did not change the rendered page.'
    }
    Stop-TestApp $window
    Write-Host 'PASS Portable import into a second library, embedded image fidelity, and continued editing'

    if ($ClipboardChecks) {
        Test-LockedClipboard
    }

    if ($RecoveryFixture) {
        Test-DamagedRecovery $RecoveryFixture
    }

    if ($SaveFailureFixture) {
        if (!$StorageChecks) {
            throw 'Specify -StorageChecks with the built storage checks executable for the save-failure fixture.'
        }
        $libraryRoot = Resolve-TestFixture $SaveFailureFixture
        $checks = (Resolve-Path -LiteralPath $StorageChecks).Path
        $saveTitle = 'Packaged save failure'
        $ready = Join-Path $libraryRoot 'save-lock-ready.txt'
        $release = Join-Path $libraryRoot 'release-save-lock.txt'
        if ((Test-Path -LiteralPath $ready) -or (Test-Path -LiteralPath $release)) {
            throw 'Prepare a fresh save-failure fixture for this run.'
        }

        Start-TestApp
        $window = Get-LibraryWindow
        $entry = Get-UiElement $window -Name $saveTitle -Type ([Windows.Automation.ControlType]::ListItem)
        $entry.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
        Invoke-Ui (Get-UiElement $window -Name 'Open selected' -Type $button)
        $window = Get-Window "$saveTitle — Local Whiteboard"
        Wait-Saved $window
        $locker = Start-Process -FilePath $checks -ArgumentList ('--hold-save-ui-lock "' + $libraryRoot + '"') -WindowStyle Hidden -PassThru
        try {
            Wait-ForResult 'SQLite write lock acquired by isolated test process' {
                if ($locker.HasExited) {
                    throw "The SQLite test lock process exited early with code $($locker.ExitCode)."
                }
                Test-Path -LiteralPath $ready
            } | Out-Null
            Invoke-Menu $window 'Insert' 'Shape…'
            $shape = Get-Window 'Insert shape'
            Invoke-Ui (Get-UiElement $shape -Name 'Insert' -Type $button)

            $statusCondition = Get-UiCondition -AutomationId 'SaveStatus'
            Wait-ForResult 'accessible save failure' {
                $status = $window.FindFirst($descendants, $statusCondition)
                $null -ne $status -and $status.Current.Name -like 'Not saved*'
            } | Out-Null
            $retry = Get-UiElement $window -Name 'Retry save' -Type $button
            $recoveryButton = Get-UiElement $window -Name 'Save recovery copy…' -Type $button
            if (!$retry.Current.IsKeyboardFocusable -or !$recoveryButton.Current.IsKeyboardFocusable) {
                throw 'The save failure actions were not keyboard focusable.'
            }
            $lockedState = (& $checks --inspect-save-ui $libraryRoot | Out-String).Trim()
            if ($LASTEXITCODE -ne 0 -or $lockedState -notmatch '(?i)Revision 1\b' -or $lockedState -match 'Rectangle') {
                throw "The blocked edit incorrectly reached the acknowledged database. $lockedState"
            }

            $rescue = Join-Path $exports 'During-save-failure.lwb'
            Invoke-Ui $recoveryButton
            Complete-FileDialog $rescue 'Save recovery copy'
            $confirm = Get-Window 'Local Whiteboard'
            Invoke-Ui (Get-UiElement $confirm -Name 'OK' -Type $button)
            if ($locker.HasExited -or !(Test-Path -LiteralPath $rescue -PathType Leaf)) {
                throw 'The recovery copy was not available while SQLite was still locked.'
            }
        } finally {
            if (!$locker.HasExited) {
                [IO.File]::WriteAllText($release, 'release')
                if (!$locker.WaitForExit(5000)) {
                    $locker.Kill()
                    $locker.WaitForExit(5000) | Out-Null
                }
            }
            $locker.Dispose()
        }

        Invoke-Ui $retry
        Wait-Saved $window
        $savedState = (& $checks --inspect-save-ui $libraryRoot | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $savedState -match '(?i)Revision 1\b' -or $savedState -notmatch 'Rectangle') {
            throw "Retry did not durably commit the surviving edit. $savedState"
        }
        $saved = Join-Path $exports 'After-save-retry.png'
        Export-TestPng $window $saved
        Stop-TestApp $window

        $libraryRoot = Join-Path $testRoot 'save-rescue-data'
        Start-TestApp
        $window = Get-LibraryWindow
        Invoke-Ui (Get-UiElement $window -Name 'Import notebook' -Type $button)
        Complete-FileDialog $rescue 'Import an editable notebook' -Open
        $window = Get-Window "$saveTitle — Local Whiteboard"
        Wait-Saved $window
        $fromCopy = Join-Path $exports 'From-save-failure-copy.png'
        Export-TestPng $window $fromCopy
        if ((Get-FileHash -LiteralPath $saved).Hash -ne (Get-FileHash -LiteralPath $fromCopy).Hash) {
            throw 'The recovery copy and the successfully retried notebook rendered differently.'
        }
        Stop-TestApp $window
        Write-Host 'PASS Real SQLite lock, accessible save error, standalone recovery copy, retry, and recovered-content match'
    }
    Write-Host "Application-level smoke checks finished. Evidence and test data: $testRoot"
} catch {
    Write-Host $_.ScriptStackTrace
    throw
} finally {
    if ($null -ne $script:app -and -not $script:app.HasExited) {
        $script:app.CloseMainWindow() | Out-Null
        if (-not $script:app.WaitForExit(1500)) {
            $script:app.Kill()
            $script:app.WaitForExit(5000) | Out-Null
        }
    }
}
