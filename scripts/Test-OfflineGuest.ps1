#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $AppRoot,
    [Parameter(Mandatory)] [string] $LogPath,
    [switch] $VerifyPortableImport,
    [switch] $VerifyLibraryLifecycle,
    [switch] $VerifyPrintPreviewBounds,
    [switch] $VerifyPrintScale,
    [switch] $VerifyCanvas,
    [string] $BackupGuardFixture,
    [ValidateRange(0, 480)] [int] $ExpectedDpi
)

$ErrorActionPreference = 'Stop'
$script:log = [IO.Path]::GetFullPath($LogPath)
$script:app = $null
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('LocalWhiteboard.OfflineGuest-' + [Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($script:log)) | Out-Null
[IO.Directory]::CreateDirectory($scratch) | Out-Null
Set-Content -LiteralPath $script:log -Value 'Local Whiteboard offline Windows guest check' -Encoding UTF8

function Write-TestLog([string] $Message) {
    $line = '[{0}] {1}' -f [DateTimeOffset]::Now.ToString('o'), $Message
    Add-Content -LiteralPath $script:log -Value $line -Encoding UTF8
    Write-Host $line
}

function Assert-Offline {
    $links = @(Get-NetAdapter -IncludeHidden | Where-Object {
        $_.Status -eq 'Up' -and $_.InterfaceDescription -notmatch 'Loopback'
    })
    $routes = @(Get-NetRoute | Where-Object { $_.DestinationPrefix -in @('0.0.0.0/0', '::/0') })
    if ($links.Count -ne 0 -or $routes.Count -ne 0) {
        throw ('The guest is not isolated. Active adapters [{0}]. Default routes [{1}].' -f
            ($links.Name -join ', '), (($routes | ForEach-Object DestinationPrefix) -join ', '))
    }
    Write-TestLog 'PASS No operational network adapter or IPv4/IPv6 default route.'
}

function Find-PackagedExe([string] $InputPath) {
    $source = Get-Item -LiteralPath $InputPath
    if (!$source.PSIsContainer -and $source.Extension -eq '.zip') {
        Write-TestLog ('Input ZIP SHA256 {0}' -f (Get-FileHash -LiteralPath $source.FullName).Hash)
        $destination = Join-Path $scratch 'Package'
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        [IO.Compression.ZipFile]::ExtractToDirectory($source.FullName, $destination)
        $source = Get-Item -LiteralPath $destination
    }
    if ($source.PSIsContainer) {
        $matches = @(Get-ChildItem -LiteralPath $source.FullName -Recurse -File -Filter 'LocalWhiteboard.exe')
        if ($matches.Count -ne 1) { throw 'The extracted package must contain one LocalWhiteboard.exe.' }
        return $matches[0].FullName
    }
    if ($source.Name -ne 'LocalWhiteboard.exe') { throw 'Supply a release ZIP, extracted package directory, or LocalWhiteboard.exe.' }
    return $source.FullName
}

function Wait-Test([string] $Description, [scriptblock] $Probe, [int] $Seconds = 50) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt $Seconds) {
        if ($null -ne $script:app -and $script:app.HasExited) {
            throw "The packaged process exited with code $($script:app.ExitCode) while waiting for $Description."
        }
        try {
            $result = & $Probe
            if ($null -ne $result -and $result -ne $false) { return $result }
        } catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 125
    }
    throw "Timed out waiting for $Description. Scratch files are in '$scratch'."
}

function Ui-Condition([string] $Name, [Windows.Automation.ControlType] $Type, [string] $Id) {
    $element = [Windows.Automation.AutomationElement]
    $conditions = @([Windows.Automation.PropertyCondition]::new($element::ProcessIdProperty, $script:app.Id))
    if ($Name) { $conditions += [Windows.Automation.PropertyCondition]::new($element::NameProperty, $Name) }
    if ($null -ne $Type) { $conditions += [Windows.Automation.PropertyCondition]::new($element::ControlTypeProperty, $Type) }
    if ($Id) { $conditions += [Windows.Automation.PropertyCondition]::new($element::AutomationIdProperty, $Id) }
    if ($conditions.Count -eq 1) { return $conditions[0] }
    return [Windows.Automation.AndCondition]::new([Windows.Automation.Condition[]] $conditions)
}

function Get-Window([string] $Name) {
    $condition = Ui-Condition $Name ([Windows.Automation.ControlType]::Window)
    Wait-Test "window '$Name'" {
        $direct = $desktop.FindFirst($children, $condition)
        if ($null -ne $direct) { return $direct }
        foreach ($owner in $desktop.FindAll($children, (Ui-Condition '' ([Windows.Automation.ControlType]::Window)))) {
            $found = $owner.FindFirst($descendants, $condition)
            if ($null -ne $found) { return $found }
        }
    }
}

function Get-Control($Parent, [string] $Name, [Windows.Automation.ControlType] $Type, [string] $Id) {
    $condition = Ui-Condition $Name $Type $Id
    Wait-Test "control '$Name' ($Id)" { $Parent.FindFirst($descendants, $condition) }
}

function Get-LiveLibraryAction([string] $Name) {
    $windowCondition = Ui-Condition 'Local Whiteboard' ([Windows.Automation.ControlType]::Window)
    $actionCondition = Ui-Condition $Name ([Windows.Automation.ControlType]::Button)
    Wait-Test "the $Name button in a live library window" {
        foreach ($candidate in $desktop.FindAll($children, $windowCondition)) {
            $action = $candidate.FindFirst($descendants, $actionCondition)
            if ($null -ne $action -and !$action.Current.IsOffscreen -and $action.Current.IsEnabled) {
                return @{ Window = $candidate; Action = $action }
            }
        }
    }
}

function Invoke-Control($Control) {
    $Control.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Set-ControlText($Control, [string] $Value) {
    $pattern = $Control.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    $pattern.SetValue($Value)
    if ($pattern.Current.Value -ne $Value) { throw 'UI Automation did not set the expected text.' }
}

function Invoke-Menu($Window, [string] $Menu, [string] $Command) {
    $menuType = [Windows.Automation.ControlType]::MenuItem
    $menuItem = Get-Control $Window $Menu $menuType
    $menuItem.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $condition = Ui-Condition $Command $menuType
    $action = Wait-Test "menu command '$Menu > $Command'" {
        $candidate = $menuItem.FindFirst($descendants, $condition)
        if ($null -eq $candidate) { $candidate = $desktop.FindFirst($descendants, $condition) }
        if ($null -ne $candidate -and !$candidate.Current.IsOffscreen) { $candidate }
    }
    Invoke-Control $action
}

function Send-UiKey($Control, [string] $Keys) {
    $Control.SetFocus()
    Wait-Test 'keyboard focus in the packaged app' {
        $focused = [Windows.Automation.AutomationElement]::FocusedElement
        $Control.Current.HasKeyboardFocus -and $null -ne $focused -and $focused.Current.ProcessId -eq $script:app.Id
    } | Out-Null
    [Windows.Forms.SendKeys]::SendWait($Keys)
}

function Complete-FileDialog([string] $Path, [string] $Caption, [switch] $Open) {
    $attempt = @{ Detail = 'Native discovery has not started.' }
    try {
        Wait-Test "native dialog '$Caption' for '$Path'" {
            $detail = ''
            $ready = [OfflineGuestNativeDialog]::TryComplete([uint32] $script:app.Id, $Caption, $Path, [ref] $detail)
            $attempt.Detail = $detail
            $ready
        } | Out-Null
    } catch {
        throw ('{0} Native dialog check: {1}' -f $_.Exception.Message, $attempt.Detail)
    }
    Write-TestLog ('Submitted native dialog {0}. {1}' -f $Caption, $attempt.Detail)
    if (!$Open) {
        Wait-Test "completed output '$Path'" {
            (Test-Path -LiteralPath $Path -PathType Leaf) -and (Get-Item -LiteralPath $Path).Length -gt 0
        } | Out-Null
    }
}

function Complete-MessageBox([string] $Text, [int] $ButtonId) {
    $attempt = @{ Detail = 'Native discovery has not started.' }
    try {
        Wait-Test "native confirmation for '$Text'" {
            $detail = ''
            $ready = [OfflineGuestNativeDialog]::TryMessageBox([uint32] $script:app.Id, 'Local Whiteboard', $Text, $ButtonId, [ref] $detail)
            $attempt.Detail = $detail
            $ready
        } | Out-Null
    } catch {
        throw ('{0} Native dialog check: {1}' -f $_.Exception.Message, $attempt.Detail)
    }
    Write-TestLog "Confirmed the native prompt for '$Text'."
}

function Select-ExportChoice($Options, [string] $Name, [string] $Key, [string] $Expected) {
    $combo = Get-Control $Options $Name ([Windows.Automation.ControlType]::ComboBox)
    Send-UiKey $combo $Key
    $selector = $combo.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern)
    Wait-Test "$Expected export selection" { @($selector.Current.GetSelection() | Where-Object { $_.Current.Name -eq $Expected }).Count -eq 1 } | Out-Null
}

function Export-Png($Window, [string] $Path, [switch] $SelectedTransparent, [switch] $VisibleCanvas) {
    Invoke-Menu $Window 'File' "Export PNG$ellipsis"
    $options = if ($VisibleCanvas) { Get-Window 'Export canvas as PNG' } else { Get-Window 'Export page as PNG' }
    $resolutionKeys = if ($VisibleCanvas) { '{HOME}{DOWN}' } else { '{HOME}' }
    Select-ExportChoice $options 'Resolution' $resolutionKeys '96 DPI'
    if ($SelectedTransparent) {
        Select-ExportChoice $options 'Background' '{END}' 'Transparent paper'
        Select-ExportChoice $options 'Area' '{END}' 'Selected region'
    }
    Invoke-Control (Get-Control $options 'Choose file' $button)
    Complete-FileDialog $Path 'Save PNG'
    $png = [IO.File]::ReadAllBytes($Path)
    if ($png.Length -lt 24 -or [BitConverter]::ToString($png, 0, 8) -ne '89-50-4E-47-0D-0A-1A-0A') {
        throw 'The exported PNG is missing a valid PNG signature.'
    }
    $width = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($png, 16))
    $height = [Net.IPAddress]::NetworkToHostOrder([BitConverter]::ToInt32($png, 20))
    if ($SelectedTransparent) {
        if ($width -ne 163 -or $height -ne 93) { throw "Selected rectangle measured ${width}x${height}, expected 163x93." }
        $bitmap = [Drawing.Bitmap]::new($Path)
        try {
            $middleX = [int]($width / 2)
            $middleY = [int]($height / 2)
            $outline = @(0..3 | ForEach-Object { $bitmap.GetPixel($middleX, $_) } | Where-Object {
                $_.A -ge 230 -and $_.R -lt 90 -and $_.G -lt 90 -and $_.B -lt 90
            })
            if ($outline.Count -eq 0 -or $bitmap.GetPixel($middleX, $middleY).A -ne 0) {
                throw 'The selected PNG lost the dark outline or transparent interior.'
            }
        } finally { $bitmap.Dispose() }
        return
    }
    if (!$VisibleCanvas -and ($width -ne 816 -or $height -ne 1056)) {
        throw "Letter PNG dimensions were ${width}x${height}, expected 816x1056."
    }
    return (Get-FileHash -LiteralPath $Path).Hash
}

function Set-LetterPage($Window) {
    Invoke-Menu $Window 'Notebook' "Page setup$ellipsis"
    $layout = Get-Window 'Page setup'
    Select-ExportChoice $layout 'Page layout' '{HOME}{DOWN}' 'Letter portrait'
    Invoke-Control (Get-Control $layout 'Apply' $button)
    Get-Control $Window 'Fit entire page' $button | Out-Null
    Wait-Saved $Window
}

function Read-CanvasPixels($Window, $Board) {
    $area = $Board.Current.BoundingRectangle
    $left = [int][Math]::Ceiling($area.Left) + 8
    $top = [int][Math]::Ceiling($area.Top) + 8
    $width = [int][Math]::Floor($area.Right) - $left - 8
    $height = [int][Math]::Floor($area.Bottom) - $top - 8
    if ($width -lt 600 -or $height -lt 350) { throw 'The guest board is too small for this mouse test.' }
    $handle = [IntPtr]$Window.Current.NativeWindowHandle
    if (![OfflineGuestWindowBounds]::OwnsPoint($handle, $left, $top) -or
        ![OfflineGuestWindowBounds]::OwnsPoint($handle, $left + $width - 1, $top + $height - 1)) {
        throw 'The verified canvas needs an unobscured foreground test window.'
    }
    $bitmap = [Drawing.Bitmap]::new($width, $height)
    $graphics = [Drawing.Graphics]::FromImage($bitmap)
    try {
        $graphics.CopyFromScreen($left, $top, 0, 0, $bitmap.Size)
        $corners = @($bitmap.GetPixel(0, 0), $bitmap.GetPixel($width - 1, 0),
            $bitmap.GetPixel(0, $height - 1), $bitmap.GetPixel($width - 1, $height - 1))
        $white = @($corners | Where-Object { $_.R -ge 248 -and $_.G -ge 248 -and $_.B -ge 248 }).Count -eq 4
        $minX = $width; $minY = $height; $maxX = -1; $maxY = -1
        for ($y = 0; $y -lt $height; $y += 2) {
            for ($x = 0; $x -lt $width; $x += 2) {
                $p = $bitmap.GetPixel($x, $y)
                if ($p.R -ge 160 -and $p.G -le 95 -and $p.B -ge 160) {
                    $minX = [Math]::Min($minX, $x); $minY = [Math]::Min($minY, $y)
                    $maxX = [Math]::Max($maxX, $x); $maxY = [Math]::Max($maxY, $y)
                }
            }
        }
        $accent = if ($maxX -gt $minX -and $maxY -gt $minY) {
            [Drawing.Rectangle]::new($left + $minX, $top + $minY, $maxX - $minX + 1, $maxY - $minY + 1)
        }
        @{ White = $white; Accent = $accent; Area = $area; Handle = $handle }
    } finally {
        $graphics.Dispose()
        $bitmap.Dispose()
    }
}

function Insert-CanvasText($Window, [string] $Value) {
    Invoke-Menu $Window 'Insert' "Text box$ellipsis"
    $dialog = Get-Window 'Insert text box'
    Set-ControlText (Get-Control $dialog 'Text' $edit) $Value
    Set-ControlText (Get-Control $dialog 'Text color (RGB or ARGB)' $edit) '#FFC800C8'
    Invoke-Control (Get-Control $dialog 'Insert' $button)
    Wait-Saved $Window
}

function Wait-CanvasTextPosition($Window, $Surface, $Expected, [string] $Description) {
    $last = @{ Accent = $null }
    try {
        Wait-Test $Description {
            $position = (Read-CanvasPixels $Window $Surface).Accent
            $last.Accent = $position
            if ($null -ne $position -and [Math]::Abs($position.Left - $Expected.Left) -le 3 -and
                [Math]::Abs($position.Top - $Expected.Top) -le 3) { return $position }
        } -Seconds 10 | Out-Null
    } catch {
        throw ('{0} Expected text at {1},{2}, last pixels {3}.' -f $_.Exception.Message,
            $Expected.Left, $Expected.Top, $last.Accent)
    }
    Wait-Saved $Window
}

function Send-CanvasHistoryKey($Window, $Surface, [byte] $Key) {
    $Surface.SetFocus()
    Wait-Test 'keyboard focus on the drawing surface' { $Surface.Current.HasKeyboardFocus } | Out-Null
    [OfflineGuestWindowBounds]::SendControlKey([IntPtr] $Window.Current.NativeWindowHandle, $Key)
}

function Test-CanvasInteraction($Window, [string] $Executable, [string] $Library, [string] $Title) {
    $surface = Get-Control $Window 'Drawing surface'
    Get-Control $Window 'Fit canvas content' $button | Out-Null
    $surface.SetFocus()
    if (!(Read-CanvasPixels $Window $surface).White) { throw 'The empty canvas did not fill the visible editor with white.' }
    Insert-CanvasText $Window 'Move this text'
    Send-UiKey $surface '{ESC}'
    $first = Read-CanvasPixels $Window $surface
    if ($null -eq $first.Accent) { throw 'The inserted text was missing from the canvas.' }
    $x = [int]($first.Accent.Left + $first.Accent.Width / 2)
    $y = [int]($first.Accent.Top + $first.Accent.Height / 2)
    [OfflineGuestWindowBounds]::Drag($first.Handle, $x, $y, $x - 150, $y - 56, $false)
    Wait-Saved $Window
    $moved = (Read-CanvasPixels $Window $surface).Accent
    if ($null -eq $moved -or [Math]::Abs($moved.Left - $first.Accent.Left + 150) -gt 5 -or
        [Math]::Abs($moved.Top - $first.Accent.Top + 56) -gt 5) { throw 'Dragging the unselected text did not move it by the mouse displacement.' }
    Write-TestLog ("PASS Drag moved text from {0},{1} to {2},{3}." -f $first.Accent.Left, $first.Accent.Top, $moved.Left, $moved.Top)
    $undo = Get-Control $Window 'Undo' $button 'UndoButton'
    $redo = Get-Control $Window 'Redo' $button 'RedoButton'
    if (!$undo.Current.IsEnabled -or $redo.Current.IsEnabled) { throw 'The moved text did not leave the expected history state.' }
    Send-CanvasHistoryKey $Window $surface 0x5A
    Wait-CanvasTextPosition $Window $surface $first.Accent 'one keyboard Undo to restore the text'
    if (!$redo.Current.IsEnabled) { throw 'Undo did not enable Redo.' }
    Send-CanvasHistoryKey $Window $surface 0x59
    Wait-CanvasTextPosition $Window $surface $moved 'one keyboard Redo to reapply the drag'
    if ($redo.Current.IsEnabled) { throw 'Redo left an unexpected extra history entry.' }
    Write-TestLog 'PASS Mouse dragged unselected text with Pen active, and Undo and Redo moved the same editable object.'

    $area = $first.Area
    $startX = [int]($area.Left + $area.Width * .25)
    $endX = [int]($area.Left + $area.Width * .85)
    $middleY = [int]($area.Top + $area.Height * .40)
    for ($i = 0; $i -lt 3; $i++) {
        [OfflineGuestWindowBounds]::Drag($first.Handle, $startX, $middleY, $endX, $middleY, $true)
    }
    $panned = Read-CanvasPixels $Window $surface
    if (!$panned.White -or $null -ne $panned.Accent) { throw 'Panning failed to reach a clean area beyond the original screen.' }
    Insert-CanvasText $Window 'Beyond the paper edge'
    if ($null -eq (Read-CanvasPixels $Window $surface).Accent) { throw 'The editor lost text inserted beyond the paper edge.' }
    $capture = Join-Path $scratch 'Visible-canvas.png'
    $hash = Export-Png $Window $capture -VisibleCanvas
    $bitmap = [Drawing.Bitmap]::new($capture)
    try {
        if ([Math]::Abs($bitmap.Width - $area.Width) -gt 3 -or [Math]::Abs($bitmap.Height - $area.Height) -gt 3) {
            throw 'The 96 DPI visible canvas PNG did not match the actual-size viewport dimensions.'
        }
    } finally { $bitmap.Dispose() }
    Close-PackagedApp $Window
    Start-PackagedApp $Executable $Library
    $reopened = Get-Window $Title
    Wait-Saved $reopened
    $hashAfter = Export-Png $reopened (Join-Path $scratch 'Visible-canvas-reopened.png') -VisibleCanvas
    if ($hash -ne $hashAfter) { throw 'The reopened canvas changed its viewport or edited pixels.' }
    Write-TestLog "PASS Canvas filled the board, accepted text beyond the original sheet, and reopened the same viewport and PNG $hash."
    Close-PackagedApp $reopened
}

function Wait-Saved($Window) {
    $condition = Ui-Condition '' ([Windows.Automation.ControlType]::Text) 'SaveStatus'
    Wait-Test 'an acknowledged local save' {
        $status = $Window.FindFirst($descendants, $condition)
        if ($null -ne $status -and $status.Current.Name -eq 'Saved locally') { $true }
    } | Out-Null
}

function Test-PrintPreviewBounds($Window) {
    Invoke-Menu $Window 'File' "Print preview$ellipsis"
    $preview = Get-Window 'Print preview'
    $print = Get-Control $preview "Print$ellipsis" $button
    $dpi = [uint32] 0
    $bounds = [OfflineGuestWindowBounds+Rect]::new()
    $work = [OfflineGuestWindowBounds+Rect]::new()
    if (![OfflineGuestWindowBounds]::TryGet([IntPtr] $preview.Current.NativeWindowHandle, [ref] $dpi, [ref] $bounds, [ref] $work)) {
        throw 'Could not read the native print preview bounds.'
    }
    $target = $print.Current.BoundingRectangle
    Write-TestLog ("Print preview at {0} DPI. Window {1}. Work area {2}. Print button {3}." -f $dpi, $bounds, $work, $target)
    if (($ExpectedDpi -and $dpi -ne $ExpectedDpi) -or
        $bounds.Left -lt $work.Left - 1 -or $bounds.Top -lt $work.Top - 1 -or
        $bounds.Right -gt $work.Right + 1 -or $bounds.Bottom -gt $work.Bottom + 1 -or
        $print.Current.IsOffscreen -or !$print.Current.IsEnabled -or $target.IsEmpty -or
        $target.Left -lt $work.Left -or $target.Top -lt $work.Top -or
        $target.Right -gt $work.Right -or $target.Bottom -gt $work.Bottom) {
        throw 'The preview or its Print button fell outside its usable display area.'
    }
    if ($VerifyPrintScale) {
        $scale = Get-Control $preview 'Print scale' ([Windows.Automation.ControlType]::ComboBox)
        $choices = $scale.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern)
        if ($choices.Current.GetSelection()[0].Current.Name -ne 'Fit to printable area') {
            throw 'Print preview did not default to the printable-area fit option.'
        }
        Select-ExportChoice $preview 'Print scale' '{END}' 'Actual size'
        Write-TestLog 'PASS Print preview defaults to Fit to printable area and exposes Actual size to keyboard selection.'
    }
    Invoke-Control (Get-Control $preview 'Cancel' $button)
    Wait-Test 'the editor to be available after closing print preview' { $Window.Current.IsEnabled } | Out-Null
    Write-TestLog 'PASS The native print preview and its Print button fit the current monitor work area.'
}

function Start-PackagedApp([string] $AppExecutable, [string] $Library) {
    $start = [Diagnostics.ProcessStartInfo]::new($AppExecutable)
    $start.WorkingDirectory = Split-Path -Parent $AppExecutable
    $start.UseShellExecute = $false
    $start.Arguments = '--data-root "' + $Library + '"'
    $script:app = [Diagnostics.Process]::Start($start)
    Write-TestLog "Started packaged process $($script:app.Id) from '$AppExecutable' with data in '$Library'."
}

function Close-PackagedApp($Window) {
    $Window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    if (!$script:app.WaitForExit(45000)) { throw 'The packaged app did not close after flushing saves.' }
    if ($script:app.ExitCode -ne 0) { throw "The packaged app exited with code $($script:app.ExitCode)." }
    $script:app.Dispose()
    $script:app = $null
}

function Insert-Text($Window, [string] $Value) {
    Invoke-Menu $Window 'Insert' "Text box$ellipsis"
    $dialog = Get-Window 'Insert text box'
    Set-ControlText (Get-Control $dialog 'Text' $edit) $Value
    Invoke-Control (Get-Control $dialog 'Insert' $button)
    Wait-Saved $Window
}

function Copy-SecondInstallation([string] $OriginalExecutable, [string] $Destination) {
    [IO.Directory]::CreateDirectory($Destination) | Out-Null
    foreach ($entry in Get-ChildItem -LiteralPath (Split-Path -Parent $OriginalExecutable) -Force) {
        Copy-Item -LiteralPath $entry.FullName -Destination $Destination -Recurse -Force
    }
    $independentExe = Join-Path $Destination 'LocalWhiteboard.exe'
    if ((Get-FileHash -LiteralPath $independentExe).Hash -ne (Get-FileHash -LiteralPath $OriginalExecutable).Hash) {
        throw 'The independently copied package executable changed bytes.'
    }
    return $independentExe
}

function New-ImageFixture([string] $Path) {
    $bitmap = [Drawing.Bitmap]::new(128, 96, [Drawing.Imaging.PixelFormat]::Format32bppArgb)
    try {
        $graphics = [Drawing.Graphics]::FromImage($bitmap)
        $brush = [Drawing.SolidBrush]::new([Drawing.Color]::FromArgb(240, 16, 180))
        try {
            $graphics.Clear([Drawing.Color]::Transparent)
            $graphics.FillRectangle($brush, 8, 8, 112, 80)
            $bitmap.Save($Path, [Drawing.Imaging.ImageFormat]::Png)
        } finally {
            $brush.Dispose()
            $graphics.Dispose()
        }
    } finally { $bitmap.Dispose() }
}

function Assert-ImagePixels([string] $Path) {
    $image = [Drawing.Bitmap]::new($Path)
    try {
        $colored = 0
        for ($y = 0; $y -lt $image.Height; $y += 8) {
            for ($x = 0; $x -lt $image.Width; $x += 8) {
                $pixel = $image.GetPixel($x, $y)
                if ($pixel.R -ge 225 -and $pixel.G -le 40 -and $pixel.B -ge 155 -and $pixel.B -le 200) {
                    $colored++
                    if ($colored -ge 5) { return }
                }
            }
        }
        throw "The exported page '$Path' is missing the embedded image's magenta pixels."
    } finally { $image.Dispose() }
}

function Check-RestoredPage($Window) {
    $condition = Ui-Condition "2. $pageName" ([Windows.Automation.ControlType]::ListItem)
    Wait-Test 'restoration of the selected second page' {
        $page = $Window.FindFirst($descendants, $condition)
        $null -ne $page -and $page.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    } | Out-Null
    Wait-Saved $Window
}

function Check-EditableText($Window, [string] $Expected, [string] $Replacement) {
    $surface = Get-Control $Window 'Drawing surface'
    Send-UiKey $surface '{ESC}'
    Send-UiKey $surface '^{LEFT}'
    Get-Control $Window '1 selected' | Out-Null
    Send-UiKey $surface '{F2}'
    $dialog = Get-Window 'Edit text box'
    $editControl = Get-Control $dialog 'Text' $edit
    if ($editControl.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).Current.Value -ne $Expected) {
        throw 'The saved text did not reopen in its editable form with the expected value.'
    }
    if ($Replacement) {
        Set-ControlText $editControl $Replacement
        Invoke-Control (Get-Control $dialog 'Apply' $button)
        Wait-Test 'the editor to be available after applying the text change' { $Window.Current.IsEnabled } | Out-Null
        Wait-Saved $Window
    } else {
        Invoke-Control (Get-Control $dialog 'Cancel' $button)
        Wait-Test 'the editor to be available after closing the text dialog' { $Window.Current.IsEnabled } | Out-Null
    }
}

function Wait-PageRows($Window, [string[]] $Expected, [string] $Selected) {
    $list = Get-Control $Window 'Notebook pages' ([Windows.Automation.ControlType]::List)
    $listItem = Ui-Condition '' ([Windows.Automation.ControlType]::ListItem)
    $heading = Ui-Condition $Selected ([Windows.Automation.ControlType]::Text) 'PageHeading'
    $surface = Get-Control $Window 'Drawing surface'
    Wait-Test ('ordered page rows [{0}], selected {1}' -f ($Expected -join ', '), $Selected) {
        $rows = $list.FindAll($children, $listItem)
        $actual = @($rows | ForEach-Object { $_.Current.Name })
        if (($actual -join [char]31) -ceq ($Expected -join [char]31) -and
            $surface.Current.IsEnabled -and $null -ne $Window.FindFirst($descendants, $heading)) {
            $row = $rows[[Array]::IndexOf($Expected, $Selected)]
            $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
        }
    } | Out-Null
}

function Invoke-LibraryMenu($Window, [string] $Command) {
    Invoke-Control (Get-Control $Window ('Notebook actions ' + [char]0x25BE) $button)
    $condition = Ui-Condition $Command ([Windows.Automation.ControlType]::MenuItem)
    $item = Wait-Test "library context menu command '$Command'" {
        $desktop.FindAll($descendants, $condition) | Where-Object { !$_.Current.IsOffscreen -and $_.Current.IsEnabled } | Select-Object -First 1
    }
    Invoke-Control $item
}

function Wait-ThumbnailImage($Row, [string] $Description) {
    Wait-Test "the embedded magenta image in $Description" {
        $bounds = $Row.Current.BoundingRectangle
        if ($Row.Current.IsOffscreen -or $bounds.IsEmpty -or $bounds.Width -lt 2 -or $bounds.Height -lt 2) { return $false }
        $bitmap = [Drawing.Bitmap]::new([int] [Math]::Floor($bounds.Width), [int] [Math]::Floor($bounds.Height))
        try {
            $graphics = [Drawing.Graphics]::FromImage($bitmap)
            try { $graphics.CopyFromScreen([int] $bounds.Left, [int] $bounds.Top, 0, 0, $bitmap.Size) }
            finally { $graphics.Dispose() }
            for ($y = 0; $y -lt $bitmap.Height; $y += 2) {
                for ($x = 0; $x -lt $bitmap.Width; $x += 2) {
                    $pixel = $bitmap.GetPixel($x, $y)
                    if ($pixel.R -ge 225 -and $pixel.G -le 40 -and $pixel.B -ge 155 -and $pixel.B -le 200) { return $true }
                }
            }
            return $false
        } finally { $bitmap.Dispose() }
    } | Out-Null
}

function New-ManualBackup($Window) {
    Invoke-Menu $Window 'File' "Backups and recovery$ellipsis"
    $dialog = Get-Window 'Backups and recovery'
    Invoke-Control (Get-Control $dialog 'Create a manual backup' $button)
    Complete-MessageBox 'Verified backup saved in' 1
    Wait-Test 'the editor to be available after creating a backup' { $Window.Current.IsEnabled } | Out-Null
}

function Open-ManualSnapshot($Window, [switch] $Previous) {
    Invoke-Menu $Window 'File' "Backups and recovery$ellipsis"
    $dialog = Get-Window 'Backups and recovery'
    $picker = Get-Control $dialog 'Managed snapshots' ([Windows.Automation.ControlType]::ComboBox)
    Send-UiKey $picker '{HOME}'
    $selection = $picker.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern)
    $newest = Wait-Test 'the newest manual snapshot to be identified by its accessible name' {
        $selection.Current.GetSelection() | Where-Object { $_.Current.Name -match '^1\. .*\sManual\s' } | Select-Object -First 1
    }
    $selected = $newest
    if ($Previous) {
        Send-UiKey $picker '{DOWN}'
        $selected = Wait-Test 'the older snapshot to have a distinct accessible name and identity' {
            $selection.Current.GetSelection() | Where-Object {
                $_.Current.Name -match '^2\. .*\sManual\s' -and ![Windows.Automation.Automation]::Compare($newest, $_)
            } | Select-Object -First 1
        }
    }
    return @{ Dialog = $dialog; Label = $selected.Current.Name }
}

function Test-BackupGuard([string] $Executable, [string] $Fixture) {
    $manifest = Get-Content -LiteralPath (Join-Path $Fixture 'backup-guard.json') -Raw | ConvertFrom-Json
    $id = [guid]::ParseExact($manifest.NotebookId, 'D').ToString('D')
    if (!$manifest.Title -or !$manifest.Text -or $manifest.GoodName -eq $manifest.BadName) {
        throw 'The backup guard fixture is missing distinct snapshots or editable text.'
    }
    $library = Join-Path $scratch 'Backup-guard-library'
    $notebookPath = Join-Path "Notebooks\$id" 'notebook.db'
    $backupPath = "Backups\$id"
    [IO.Directory]::CreateDirectory((Join-Path $library "Notebooks\$id")) | Out-Null
    [IO.Directory]::CreateDirectory((Join-Path $library $backupPath)) | Out-Null
    Copy-Item -LiteralPath (Join-Path $Fixture $notebookPath) -Destination (Join-Path $library $notebookPath)
    $backupHashes = @{}
    foreach ($name in @($manifest.GoodName, $manifest.BadName)) {
        if ($name -notmatch '^manual_[A-Za-z0-9_]+\.lwb$') { throw 'Use two managed manual snapshots in the backup guard fixture.' }
        $backupFile = Join-Path $backupPath $name
        $localFile = Join-Path $library $backupFile
        Copy-Item -LiteralPath (Join-Path $Fixture $backupFile) -Destination $localFile
        $backupHashes[$localFile] = (Get-FileHash -LiteralPath $localFile).Hash
    }

    Start-PackagedApp $Executable $library
    $window = (Get-LiveLibraryAction '+ New notebook').Window
    $row = Get-Control $window $manifest.Title ([Windows.Automation.ControlType]::ListItem)
    $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    $previous = Open-ManualSnapshot $window -Previous
    Invoke-Control (Get-Control $previous.Dialog "Delete selected snapshot$ellipsis" $button)
    Complete-MessageBox $previous.Label 6
    Complete-MessageBox 'Keep the latest verified backup' 1
    Wait-Test 'the library to be available after protecting its snapshot' { $window.Current.IsEnabled } | Out-Null
    foreach ($entry in $backupHashes.GetEnumerator()) {
        if ((Get-FileHash -LiteralPath $entry.Key).Hash -ne $entry.Value) {
            throw 'The rejected deletion changed a snapshot.'
        }
    }
    $previous = Open-ManualSnapshot $window -Previous
    Invoke-Control (Get-Control $previous.Dialog 'Restore selected snapshot as a new notebook' $button)
    $editorTitle = '{0} (recovered) {1} Local Whiteboard' -f $manifest.Title, [char]0x2014
    $recovered = Get-Window $editorTitle
    Check-EditableText $recovered $manifest.Text
    if (@(Get-ChildItem -LiteralPath (Join-Path $library 'Notebooks') -Directory).Count -ne 2) {
        throw 'Recovering the protected backup did not create a separate copy.'
    }
    Close-PackagedApp $recovered
    Write-TestLog 'PASS The Backups and recovery dialog refused to delete the last restorable snapshot when a newer snapshot had a damaged text payload. Both files retained their hashes and the older snapshot restored as a separate notebook with editable text.'
}

function Test-LibraryLifecycle($Window, [string] $Executable, [string] $Library, [string] $PageHash, [string] $Text) {
    $item = [Windows.Automation.ControlType]::ListItem
    $title = 'Offline management notebook'
    $titleCopy = "$title (copy)"
    $editorSuffix = ' {0} Local Whiteboard' -f [char]0x2014
    $originalId = (Get-ChildItem -LiteralPath (Join-Path $Library 'Notebooks') -Directory | Select-Object -First 1).Name

    Invoke-Menu $Window 'Notebook' "Rename page$ellipsis"
    $prompt = Get-Window 'Rename page'
    Set-ControlText (Get-Control $prompt 'Page title' $edit) 'Evidence sheet'
    Invoke-Control (Get-Control $prompt 'Save' $button)
    Wait-PageRows $Window @('1. Page 1', '2. Evidence sheet') '2. Evidence sheet'
    Wait-ThumbnailImage (Get-Control $Window '2. Evidence sheet' $item) 'the page thumbnail'
    Invoke-Menu $Window 'Notebook' 'Duplicate page'
    Wait-PageRows $Window @('1. Page 1', '2. Evidence sheet', '3. Evidence sheet (copy)') '3. Evidence sheet (copy)'
    if ((Export-Png $Window (Join-Path $scratch 'Duplicated-page.png')) -ne $PageHash) {
        throw 'The duplicated page changed the rendered objects.'
    }

    Invoke-Menu $Window 'Notebook' 'Move page up'
    Wait-PageRows $Window @('1. Page 1', '2. Evidence sheet (copy)', '3. Evidence sheet') '2. Evidence sheet (copy)'
    Invoke-Menu $Window 'Notebook' 'Move page down'
    Wait-PageRows $Window @('1. Page 1', '2. Evidence sheet', '3. Evidence sheet (copy)') '3. Evidence sheet (copy)'
    Invoke-Menu $Window 'Notebook' 'Move page up'
    Wait-PageRows $Window @('1. Page 1', '2. Evidence sheet (copy)', '3. Evidence sheet') '2. Evidence sheet (copy)'
    Invoke-Menu $Window 'Notebook' 'Move page up'
    $restoredRows = @('1. Evidence sheet (copy)', '2. Page 1', '3. Evidence sheet')
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    Invoke-Menu $Window 'Notebook' 'Move page to Trash'
    Complete-MessageBox 'Evidence sheet (copy)' 6
    Wait-PageRows $Window @('1. Page 1', '2. Evidence sheet') '1. Page 1'
    Invoke-Menu $Window 'Notebook' "Restore pages$ellipsis"
    $prompt = Get-Window 'Restore a page'
    Invoke-Control (Get-Control $prompt 'Restore' $button)
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    Wait-Saved $Window
    if ((Export-Png $Window (Join-Path $scratch 'Restored-page.png')) -ne $PageHash) {
        throw 'Restoring the trashed page changed its rendered objects.'
    }
    Write-TestLog 'PASS Renamed, duplicated, reordered, trashed and restored an editable page. Page numbering, selection, and rendered thumbnail matched.'

    Invoke-Menu $Window 'Notebook' "Rename notebook$ellipsis"
    $prompt = Get-Window 'Rename notebook'
    Set-ControlText (Get-Control $prompt 'Notebook title' $edit) $title
    Invoke-Control (Get-Control $prompt 'Save' $button)
    $Window = Get-Window ($title + $editorSuffix)
    Wait-Saved $Window
    Invoke-Menu $Window 'File' 'Library'
    $libraryWindow = Get-Window 'Local Whiteboard'
    $row = Get-Control $libraryWindow $title $item
    Wait-ThumbnailImage $row 'the notebook cover'
    $search = Get-Control $libraryWindow 'Search notebook titles' $edit
    $originalCondition = Ui-Condition $title $item
    Set-ControlText $search 'no matching notebook'
    Wait-Test 'search excludes the original notebook' { $null -eq $libraryWindow.FindFirst($descendants, $originalCondition) } | Out-Null
    Set-ControlText $search 'MANAGEMENT'
    $row = Get-Control $libraryWindow $title $item
    $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-LibraryMenu $libraryWindow 'Duplicate notebook'
    $Window = Get-Window ($titleCopy + $editorSuffix)
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    Wait-Saved $Window
    $copies = @(Get-ChildItem -LiteralPath (Join-Path $Library 'Notebooks') -Directory)
    if ($copies.Count -ne 2 -or $copies.Name -notcontains $originalId) {
        throw 'The original notebook and duplicate did not retain separate managed identities.'
    }
    if ((Export-Png $Window (Join-Path $scratch 'Duplicated-notebook.png')) -ne $PageHash) {
        throw 'The duplicated notebook changed its selected page or embedded image.'
    }
    Check-EditableText $Window $Text 'This edit belongs only to the copied notebook.'
    if ((Export-Png $Window (Join-Path $scratch 'Duplicated-notebook-edited.png')) -eq $PageHash) {
        throw 'The edit to the copied notebook did not change its export.'
    }
    Invoke-Menu $Window 'File' 'Library'
    $libraryWindow = Get-Window 'Local Whiteboard'
    $row = Get-Control $libraryWindow $title $item
    $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-LibraryMenu $libraryWindow 'Move notebook to Trash'
    Complete-MessageBox $title 6
    Wait-Test 'the original notebook leaves the active library' { $null -eq $libraryWindow.FindFirst($descendants, $originalCondition) } | Out-Null
    Get-Control $libraryWindow $titleCopy $item | Out-Null
    $trash = Get-Control $libraryWindow 'Trash'
    Send-UiKey $trash ' '
    $row = Get-Control $libraryWindow $title $item
    $row.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Invoke-LibraryMenu $libraryWindow 'Restore notebook'
    $Window = Get-Window ($title + $editorSuffix)
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    Check-EditableText $Window $Text
    if ((Export-Png $Window (Join-Path $scratch 'Restored-notebook.png')) -ne $PageHash) {
        throw 'Restoring the source notebook changed its page or included an edit made in the duplicate.'
    }
    Close-PackagedApp $Window
    Start-PackagedApp $Executable $Library
    $Window = Get-Window ($title + $editorSuffix)
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    if ((Export-Png $Window (Join-Path $scratch 'Restored-notebook-reopened.png')) -ne $PageHash) {
        throw 'Reopening the restored notebook changed its selected page or persisted contents.'
    }
    Write-TestLog 'PASS Renamed and searched the library, observed its rendered cover, edited an independent notebook duplicate, and restored and reopened the original from Trash.'

    $backupFolder = Join-Path (Join-Path $Library 'Backups') $originalId
    New-ManualBackup $Window
    $previous = @(Get-ChildItem -LiteralPath $backupFolder -File -Filter 'manual_*.lwb')
    if ($previous.Count -ne 1) { throw 'Expected one verified manual snapshot after the first backup.' }
    New-ManualBackup $Window
    $latest = @(Get-ChildItem -LiteralPath $backupFolder -File -Filter 'manual_*.lwb' |
        Where-Object { $_.Name -ne $previous[0].Name })
    if ($latest.Count -ne 1) { throw 'Expected a second independent manual snapshot.' }
    $latestHash = (Get-FileHash -LiteralPath $latest[0].FullName).Hash

    $backup = Open-ManualSnapshot $Window -Previous
    Invoke-Control (Get-Control $backup.Dialog "Delete selected snapshot$ellipsis" $button)
    Complete-MessageBox $backup.Label 6
    Wait-Test 'the older manual snapshot to leave the backup folder' { !(Test-Path -LiteralPath $previous[0].FullName) } | Out-Null
    if ((Get-FileHash -LiteralPath $latest[0].FullName).Hash -ne $latestHash) {
        throw 'Deleting the older snapshot changed the latest verified backup.'
    }
    Write-TestLog 'PASS Identified two distinct accessible snapshot entries, confirmed deletion of the named older snapshot, and preserved the latest file byte for byte.'

    $external = Join-Path $scratch 'External-backup.lwb'
    Invoke-Menu $Window 'File' "Backups and recovery$ellipsis"
    $backupDialog = Get-Window 'Backups and recovery'
    Invoke-Control (Get-Control $backupDialog "Save a backup to another location$ellipsis" $button)
    Complete-FileDialog $external 'Save manual backup'
    Complete-MessageBox 'Verified backup saved in' 1
    Wait-Test 'the editor to be available after exporting a backup' { $Window.Current.IsEnabled } | Out-Null
    $externalHash = (Get-FileHash -LiteralPath $external).Hash

    $backup = Open-ManualSnapshot $Window
    Invoke-Control (Get-Control $backup.Dialog 'Restore selected snapshot as a new notebook' $button)
    $Window = Get-Window ("$title (recovered)" + $editorSuffix)
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    Check-EditableText $Window $Text
    if ((Export-Png $Window (Join-Path $scratch 'Manual-backup-recovered.png')) -ne $PageHash) {
        throw 'Restoring the manual backup changed the editable notebook export.'
    }
    if (@(Get-ChildItem -LiteralPath (Join-Path $Library 'Notebooks') -Directory).Count -ne 3) {
        throw 'Restoring from the backup did not create a separate managed notebook.'
    }
    Write-TestLog 'PASS Created a manual backup through the app and restored an independent editable notebook with the same page order, text and embedded image.'

    $blankPage = Get-Control $Window $restoredRows[1] $item
    $blankPage.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Select()
    Wait-PageRows $Window $restoredRows $restoredRows[1]
    Invoke-Menu $Window 'Insert' "Shape$ellipsis"
    $shape = Get-Window 'Insert shape'
    Invoke-Control (Get-Control $shape 'Insert' $button)
    Get-Control $Window '1 selected' ([Windows.Automation.ControlType]::Text) | Out-Null
    Export-Png $Window (Join-Path $scratch 'Selected-transparent.png') -SelectedTransparent
    Write-TestLog 'PASS Exported a selected rectangle through the native PNG dialog. The exact 163x93 crop preserved the dark outline and transparent interior.'

    Invoke-Menu $Window 'File' "Backups and recovery$ellipsis"
    $backupDialog = Get-Window 'Backups and recovery'
    Invoke-Control (Get-Control $backupDialog "Restore an external backup file$ellipsis" $button)
    Complete-FileDialog $external 'Restore an external notebook backup' -Open
    Wait-Test 'a fourth managed notebook after restoring the external backup' {
        @(Get-ChildItem -LiteralPath (Join-Path $Library 'Notebooks') -Directory).Count -eq 4
    } | Out-Null
    $Window = Get-Window ("$title (recovered)" + $editorSuffix)
    Wait-PageRows $Window $restoredRows $restoredRows[0]
    Check-EditableText $Window $Text
    if ((Export-Png $Window (Join-Path $scratch 'External-backup-recovered.png')) -ne $PageHash -or
        (Get-FileHash -LiteralPath $external).Hash -ne $externalHash) {
        throw 'Restoring the external backup changed its source file or recovered page.'
    }
    Write-TestLog 'PASS Saved an external backup and restored it as a separate editable notebook. The source backup and recovered page matched their original checksums.'
    return $Window
}

try {
    Write-TestLog "Scratch files '$scratch'."
    $os = Get-CimInstance Win32_OperatingSystem
    Write-TestLog "Guest $($os.Caption), $($os.OSArchitecture), Windows build $($os.BuildNumber). PowerShell $($PSVersionTable.PSVersion)."
    Assert-Offline
    if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne [Threading.ApartmentState]::MTA) {
        throw 'Start Windows PowerShell with -MTA from the unlocked guest desktop.'
    }
    $dotnet = Get-Command dotnet.exe -CommandType Application -ErrorAction SilentlyContinue
    $programDotnet = Join-Path ([Environment]::GetFolderPath([Environment+SpecialFolder]::ProgramFiles)) 'dotnet\dotnet.exe'
    if ($null -ne $dotnet -or (Test-Path -LiteralPath $programDotnet)) {
        throw 'A system dotnet.exe is present. Run the clean-install check in the stock guest without a separate modern .NET installation.'
    }
    Add-Type -AssemblyName UIAutomationClient,UIAutomationTypes,System.Windows.Forms,System.Drawing
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

public static class OfflineGuestWindowBounds
{
    [StructLayout(LayoutKind.Sequential)]
    public struct Rect
    {
        public int Left, Top, Right, Bottom;
        public override string ToString() { return String.Format("{0},{1},{2},{3}", Left, Top, Right - Left, Bottom - Top); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Rect Monitor, Work;
        public uint Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr value);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
    [DllImport("user32.dll", EntryPoint="GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr window, out Rect bounds);
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] private static extern void mouse_event(uint flags, int dx, int dy, uint data, UIntPtr extra);
    [DllImport("user32.dll")] private static extern void keybd_event(byte key, byte scanCode, uint flags, UIntPtr extra);

    public static bool OwnsPoint(IntPtr window, int x, int y)
    {
        if (window == IntPtr.Zero || GetForegroundWindow() != window) return false;
        return GetAncestor(WindowFromPoint(new Point { X = x, Y = y }), 2) == window;
    }

    public static void Drag(IntPtr window, int x, int y, int endX, int endY, bool middle)
    {
        Move(window, x, y);
        mouse_event(middle ? 0x20u : 0x02u, 0, 0, 0, UIntPtr.Zero);
        try
        {
            for (int step = 1; step <= 10; step++)
                Move(window, x + (endX - x) * step / 10, y + (endY - y) * step / 10);
        }
        finally { mouse_event(middle ? 0x40u : 0x04u, 0, 0, 0, UIntPtr.Zero); }
        Thread.Sleep(120);
    }

    public static void SendControlKey(IntPtr window, byte key)
    {
        if (window == IntPtr.Zero || GetForegroundWindow() != window)
            throw new InvalidOperationException("The keyboard shortcut does not target the foreground test window.");
        const byte control = 0xA2;
        const uint keyUp = 2;
        keybd_event(control, 0, 0, UIntPtr.Zero);
        try
        {
            Thread.Sleep(80);
            if (GetForegroundWindow() != window)
                throw new InvalidOperationException("The test window lost focus during the keyboard shortcut.");
            keybd_event(key, 0, 0, UIntPtr.Zero);
            Thread.Sleep(80);
            keybd_event(key, 0, keyUp, UIntPtr.Zero);
            Thread.Sleep(80);
        }
        finally { keybd_event(control, 0, keyUp, UIntPtr.Zero); }
    }

    private static void Move(IntPtr window, int x, int y)
    {
        if (!OwnsPoint(window, x, y) || !SetCursorPos(x, y))
            throw new InvalidOperationException("The synthetic drag left the foreground test window.");
        Thread.Sleep(40);
    }

    public static bool TryGet(IntPtr window, out uint dpi, out Rect bounds, out Rect work)
    {
        dpi = 0;
        bounds = new Rect();
        work = new Rect();
        IntPtr previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        if (previous == IntPtr.Zero) return false;
        try
        {
            IntPtr monitor = MonitorFromWindow(window, 2);
            MonitorInfo info = new MonitorInfo { Size = Marshal.SizeOf(typeof(MonitorInfo)) };
            if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) || !GetWindowRect(window, out bounds))
                return false;
            dpi = GetDpiForWindow(window);
            work = info.Work;
            return dpi != 0;
        }
        finally { SetThreadDpiAwarenessContext(previous); }
    }
}

public static class OfflineGuestNativeDialog
{
    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ThreadInfo
    {
        public uint Size, Flags;
        public IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
        public Rect CaretBounds;
    }

    private delegate bool Enumerator(IntPtr window, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(Enumerator callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, Enumerator callback, IntPtr data);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsChild(IntPtr parent, IntPtr child);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetDlgItem(IntPtr parent, int id);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo information);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr window, StringBuilder buffer, int capacity);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr window, StringBuilder buffer, int capacity);

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr parameter, IntPtr data, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern IntPtr SendText(IntPtr window, uint message, IntPtr parameter, string data, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint="SendMessageTimeoutW", CharSet=CharSet.Unicode)]
    private static extern IntPtr ReadText(IntPtr window, uint message, IntPtr parameter, StringBuilder data, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll", EntryPoint="PostMessageW")]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr parameter, IntPtr data);

    private static List<IntPtr> VisibleDialogs(uint process, string caption)
    {
        List<IntPtr> dialogs = new List<IntPtr>();
        EnumWindows(delegate(IntPtr window, IntPtr unused) {
            if (IsWindowVisible(window) && ClassName(window) == "#32770" && OwnedBy(window, process) && Caption(window) == caption)
                dialogs.Add(window);
            return true;
        }, IntPtr.Zero);
        return dialogs;
    }

    public static bool TryMessageBox(uint process, string caption, string expectedText, int buttonId, out string detail)
    {
        List<IntPtr> dialogs = VisibleDialogs(process, caption);
        detail = "Expected one visible confirmation owned by the packaged process; found " + dialogs.Count + ".";
        if (dialogs.Count != 1)
            return false;
        IntPtr dialog = dialogs[0];
        IntPtr accept = IntPtr.Zero;
        string expectedButton = buttonId == 6 ? "Yes" : "OK";
        List<string> children = new List<string>();
        bool confirmed = false;
        EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
            if (!IsWindowVisible(child))
                return true;
            string name = ClassName(child);
            int id = GetDlgCtrlID(child);
            StringBuilder text = new StringBuilder(4096);
            IntPtr length;
            if (ReadText(child, 0x000D, new IntPtr(text.Capacity), text, 2, 500, out length) == IntPtr.Zero)
                text.Clear();
            string value = text.ToString();
            children.Add(name + " (" + id + ", " + value.Length + " characters)");
            if (name == "Button" && IsWindowEnabled(child) &&
                (id == buttonId || value.Replace("&", "") == expectedButton))
                accept = child;
            confirmed |= value.IndexOf(expectedText, StringComparison.Ordinal) >= 0;
            return true;
        }, IntPtr.Zero);
        detail = "Matched the message body: " + confirmed + ". Window controls: " + String.Join(", ", children.ToArray()) + ".";
        return confirmed && accept != IntPtr.Zero && OwnedBy(dialog, process) && PostMessage(accept, 0x00F5, IntPtr.Zero, IntPtr.Zero);
    }

    public static bool TryComplete(uint process, string caption, string filename, out string detail)
    {
        List<IntPtr> dialogs = VisibleDialogs(process, caption);
        detail = "Expected one visible #32770 with the exact caption and packaged process or owner; found " + dialogs.Count + ".";
        if (dialogs.Count != 1)
            return false;

        IntPtr dialog = dialogs[0];
        IntPtr edit = FileNameEdit(dialog, out detail);
        if (edit == IntPtr.Zero || !OwnedBy(dialog, process) || !IsEditableChild(dialog, edit))
            return false;
        if (!Replace(edit, filename))
        {
            detail += " The native edit did not accept or echo the scratch path.";
            return false;
        }

        IntPtr accept = GetDlgItem(dialog, 1);
        if (accept == IntPtr.Zero)
        {
            EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
                if (GetDlgCtrlID(child) != 1 || ClassName(child) != "Button" || !IsWindowVisible(child))
                    return true;
                accept = child;
                return false;
            }, IntPtr.Zero);
        }
        if (accept != IntPtr.Zero && (!IsChild(dialog, accept) || !IsWindowEnabled(accept)))
        {
            detail += " Its confirmation button is unavailable.";
            return false;
        }
        if (!OwnedBy(dialog, process) || !IsWindowVisible(dialog) || Caption(dialog) != caption ||
            !PostMessage(dialog, 0x111, new IntPtr(1), accept))
        {
            detail += " The verified dialog did not accept the submit command.";
            return false;
        }
        return true;
    }

    private static IntPtr FileNameEdit(IntPtr dialog, out string detail)
    {
        List<IntPtr> edits = new List<IntPtr>();
        EnumChildWindows(dialog, delegate(IntPtr child, IntPtr unused) {
            if (IsEditableChild(dialog, child)) edits.Add(child);
            return true;
        }, IntPtr.Zero);
        foreach (IntPtr edit in edits)
        {
            for (IntPtr parent = edit; parent != IntPtr.Zero && parent != dialog; parent = GetParent(parent))
            {
                if (GetDlgCtrlID(parent) == 1148)
                {
                    detail = "Used the edit inside the native filename combo (1148).";
                    return edit;
                }
            }
        }
        uint ignored;
        uint thread = GetWindowThreadProcessId(dialog, out ignored);
        ThreadInfo information = new ThreadInfo { Size = (uint)Marshal.SizeOf(typeof(ThreadInfo)) };
        if (thread != 0 && GetGUIThreadInfo(thread, ref information) && IsEditableChild(dialog, information.Focus))
        {
            detail = "Used the GUI thread's focused edit inside the verified dialog.";
            return information.Focus;
        }
        foreach (IntPtr edit in edits)
        {
            int id = GetDlgCtrlID(edit);
            if (id == 1001 || id == 1152)
            {
                detail = "Used the native filename edit control ID " + id + ".";
                return edit;
            }
        }
        detail = "The verified dialog has " + edits.Count + " visible enabled Edit descendants.";
        return edits.Count == 1 ? edits[0] : IntPtr.Zero;
    }

    private static bool IsEditableChild(IntPtr dialog, IntPtr edit)
    {
        return edit != IntPtr.Zero && IsChild(dialog, edit) && IsWindowVisible(edit) && IsWindowEnabled(edit) && ClassName(edit) == "Edit";
    }

    private static bool OwnedBy(IntPtr window, uint expectedProcess)
    {
        for (int depth = 0; depth < 16 && window != IntPtr.Zero; depth++, window = GetWindow(window, 4))
        {
            uint process;
            if (GetWindowThreadProcessId(window, out process) != 0 && process == expectedProcess)
                return true;
        }
        return false;
    }

    private static string Caption(IntPtr window)
    {
        StringBuilder text = new StringBuilder(260);
        GetWindowText(window, text, text.Capacity);
        return text.ToString();
    }

    private static string ClassName(IntPtr window)
    {
        StringBuilder text = new StringBuilder(128);
        GetClassName(window, text, text.Capacity);
        return text.ToString();
    }

    private static bool Replace(IntPtr edit, string filename)
    {
        IntPtr ignored;
        StringBuilder echo = new StringBuilder(filename.Length + 2);
        return SendMessage(edit, 0xB1, IntPtr.Zero, new IntPtr(-1), 2, 4000, out ignored) != IntPtr.Zero &&
               SendText(edit, 0xC2, new IntPtr(1), filename, 2, 4000, out ignored) != IntPtr.Zero &&
               ReadText(edit, 0xD, new IntPtr(echo.Capacity), echo, 2, 4000, out ignored) != IntPtr.Zero &&
               echo.ToString() == filename;
    }
}
'@
    $executable = Find-PackagedExe $AppRoot
    $program = Split-Path -Parent $executable
    foreach ($component in @('coreclr.dll', 'PresentationFramework.dll', 'e_sqlite3.dll')) {
        if (!(Test-Path -LiteralPath (Join-Path $program $component) -PathType Leaf)) { throw "Package is missing $component." }
    }
    Write-TestLog ('Self-contained executable SHA256 {0}' -f (Get-FileHash -LiteralPath $executable).Hash)
    $data = Join-Path $scratch 'Library-1'
    $otherData = Join-Path $scratch 'Library-2'
    $desktop = [Windows.Automation.AutomationElement]::RootElement
    $children = [Windows.Automation.TreeScope]::Children
    $descendants = [Windows.Automation.TreeScope]::Descendants
    $button = [Windows.Automation.ControlType]::Button
    $edit = [Windows.Automation.ControlType]::Edit
    $ellipsis = [string][char]0x2026
    $notebookTitle = 'Offline guest notebook'
    $pageName = 'Offline guest page'
    $editableText = 'Editable text created offline on clean Windows.'
    $editorTitle = '{0} {1} Local Whiteboard' -f $notebookTitle, [char]0x2014

    Start-PackagedApp $executable $data
    $window = Get-Window 'Local Whiteboard'
    $visible = Wait-Test 'the startup window to fit its monitor work area' {
        $dpi = [uint32] 0
        $bounds = [OfflineGuestWindowBounds+Rect]::new()
        $work = [OfflineGuestWindowBounds+Rect]::new()
        if ([OfflineGuestWindowBounds]::TryGet([IntPtr] $window.Current.NativeWindowHandle, [ref] $dpi, [ref] $bounds, [ref] $work) -and
            $bounds.Left -ge $work.Left - 1 -and $bounds.Top -ge $work.Top - 1 -and
            $bounds.Right -le $work.Right + 1 -and $bounds.Bottom -le $work.Bottom + 1) {
            @{ Bounds = $bounds; Work = $work; Dpi = $dpi }
        }
    }
    if ($ExpectedDpi -and $ExpectedDpi -ne $visible.Dpi) { throw "Expected native window DPI $ExpectedDpi, observed $($visible.Dpi)." }
    Write-TestLog ("PASS Startup window fits the monitor work area at {0} DPI. Window {1}. Work area {2}." -f $visible.Dpi, $visible.Bounds, $visible.Work)
    try {
        $newNotebook = (Get-LiveLibraryAction '+ New notebook').Action
    } catch {
        foreach ($candidate in $desktop.FindAll($children, (Ui-Condition '' ([Windows.Automation.ControlType]::Window)))) {
            $description = $candidate.FindAll($descendants, [Windows.Automation.Condition]::TrueCondition) |
                Select-Object -First 36 | ForEach-Object { '{0}: {1}' -f $_.Current.ControlType.ProgrammaticName, $_.Current.Name }
            Write-TestLog ("Startup window '{0}' ({1}): {2}" -f $candidate.Current.Name, $candidate.Current.NativeWindowHandle, ($description -join ' | '))
        }
        throw
    }
    Invoke-Control $newNotebook
    $notebook = Get-Window 'New notebook'
    Set-ControlText (Get-Control $notebook 'Notebook title' $edit) $notebookTitle
    Invoke-Control (Get-Control $notebook 'Create' $button)
    $window = Get-Window $editorTitle
    Wait-Saved $window
    if ($VerifyCanvas) {
        if ($visible.Dpi -ne 96 -or $env:USERNAME -ne 'WhiteboardTester') {
            throw 'Run the direct mouse and canvas check at 96 DPI in the dedicated guest account.'
        }
        Test-CanvasInteraction $window $executable $data $editorTitle
        Assert-Offline
        Write-TestLog 'RESULT PASS'
        return
    }
    if ($null -ne $window.FindFirst($descendants, (Ui-Condition 'Fit canvas content' $button))) {
        Set-LetterPage $window
    }
    if ($VerifyPrintPreviewBounds -or $VerifyPrintScale) {
        Test-PrintPreviewBounds $window
    }
    Invoke-Control (Get-Control $window 'Add page' $button)
    $newPage = Get-Window 'Add page'
    Set-ControlText (Get-Control $newPage 'Page title' $edit) $pageName
    Invoke-Control (Get-Control $newPage 'Apply' $button)
    Check-RestoredPage $window
    $blank = Export-Png $window (Join-Path $scratch 'Page-blank.png')

    $sourcePng = Join-Path $scratch 'Source-image.png'
    New-ImageFixture $sourcePng
    Invoke-Menu $window 'Insert' "Image$ellipsis"
    Complete-FileDialog $sourcePng 'Insert PNG or JPEG images' -Open
    Get-Control $window '1 selected' | Out-Null
    Wait-Saved $window
    Move-Item -LiteralPath $sourcePng -Destination (Join-Path $scratch 'Source-image-relocated.png')
    if (Test-Path -LiteralPath $sourcePng) { throw 'The original source path is still available.' }

    Invoke-Menu $window 'Insert' "Shape$ellipsis"
    $shape = Get-Window 'Insert shape'
    Invoke-Control (Get-Control $shape 'Insert' $button)
    Get-Control $window '1 selected' | Out-Null
    Wait-Saved $window
    Insert-Text $window $editableText
    $savedPngPath = Join-Path $scratch 'Page-saved.png'
    $savedPng = Export-Png $window $savedPngPath
    Assert-ImagePixels $savedPngPath
    if ($savedPng -eq $blank) { throw 'The rendered page stayed blank after creating editable objects.' }
    $snapshot = Join-Path $scratch 'Portable.lwb'
    Invoke-Menu $window 'File' "Export editable notebook$ellipsis"
    Complete-FileDialog $snapshot 'Export editable notebook'
    $sqlite = [IO.File]::ReadAllBytes($snapshot)
    if ($sqlite.Length -lt 16 -or [Text.Encoding]::ASCII.GetString($sqlite, 0, 16).TrimEnd([char] 0) -ne 'SQLite format 3') {
        throw 'The editable snapshot is not a complete SQLite-format file.'
    }
    Write-TestLog "PASS Created a second page with editable text, a shape, and an embedded image. Relocated the PNG source and verified colored pixels in the exported page. PNG SHA256 $savedPng. LWB SHA256 $((Get-FileHash -LiteralPath $snapshot).Hash)."

    Close-PackagedApp $window
    Start-PackagedApp $executable $data
    $window = Get-Window $editorTitle
    Check-RestoredPage $window
    Check-EditableText $window $editableText
    $reopenedPngPath = Join-Path $scratch 'Page-reopened.png'
    $reopenedPng = Export-Png $window $reopenedPngPath
    Assert-ImagePixels $reopenedPngPath
    if ($reopenedPng -ne $savedPng) { throw 'The rendered PNG changed after reopening the saved page.' }
    Write-TestLog "PASS Closed and reopened from local storage, restored the selected page, editable text, and embedded image pixels. Byte-identical PNG SHA256 $reopenedPng."
    if ($VerifyLibraryLifecycle) {
        $window = Test-LibraryLifecycle $window $executable $data $reopenedPng $editableText
    }
    Close-PackagedApp $window

    if ($VerifyPortableImport) {
        $importExecutable = Copy-SecondInstallation $executable (Join-Path $scratch 'Second-installation')
        Start-PackagedApp $importExecutable $otherData
        Invoke-Control (Get-LiveLibraryAction 'Import notebook').Action
        Complete-FileDialog $snapshot 'Import an editable notebook' -Open
        $window = Get-Window $editorTitle
        Check-RestoredPage $window
        $importedPngPath = Join-Path $scratch 'Page-imported.png'
        $importedPng = Export-Png $window $importedPngPath
        Assert-ImagePixels $importedPngPath
        if ($importedPng -ne $savedPng) { throw 'Import into a fresh library changed the rendered content.' }
        Check-EditableText $window $editableText 'Changed the original text after importing the notebook while offline.'
        $editedPngPath = Join-Path $scratch 'Page-imported-edited.png'
        $editedPng = Export-Png $window $editedPngPath
        Assert-ImagePixels $editedPngPath
        if ($editedPng -eq $savedPng) { throw 'Editing the imported notebook did not change the rendered content.' }
        Close-PackagedApp $window
        Write-TestLog "PASS Imported from an independent second installation into a fresh library. Embedded image pixels persisted and the original text remained editable. Updated PNG SHA256 $editedPng."
    }
    if ($BackupGuardFixture) {
        Test-BackupGuard $executable $BackupGuardFixture
    }
    Assert-Offline
    Write-TestLog 'RESULT PASS'
} catch {
    Write-TestLog ('RESULT FAIL: {0}' -f $_.Exception.Message)
    Write-TestLog $_.ScriptStackTrace
    throw
} finally {
    if ($null -ne $script:app) {
        if (!$script:app.HasExited) { $script:app.Kill() }
        $script:app.Dispose()
    }
}
