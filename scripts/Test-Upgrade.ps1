#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $OldPackage,
    [Parameter(Mandatory)] [string] $NewPackage
)

$ErrorActionPreference = 'Stop'
if ([Threading.Thread]::CurrentThread.GetApartmentState() -ne [Threading.ApartmentState]::MTA) {
    throw 'Run from an unlocked Windows desktop with pwsh -MTA -File scripts/Test-Upgrade.ps1.'
}
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing.Common
Add-Type -Path (Join-Path $PSScriptRoot 'Test-NativeFileDialog.cs')

$oldZip = (Resolve-Path -LiteralPath $OldPackage).Path
$newZip = (Resolve-Path -LiteralPath $NewPackage).Path
$root = Join-Path ([IO.Path]::GetTempPath()) ('LocalWhiteboard.Upgrade-' + [Guid]::NewGuid().ToString('N'))
$oldInstall = Join-Path $root 'Prior-application'
$newInstall = Join-Path $root 'Upgraded-application'
$dataRoot = Join-Path $root 'Notebooks-and-settings'
$importRoot = Join-Path $root 'Separate-import-library'
$exports = Join-Path $root 'Evidence'
$reinstallText = 'This text remains editable after removing and reinstalling the program files.'
$title = 'Upgrade verification notebook'
$page = '2. Retained page'
$script:app = $null
$desktop = [Windows.Automation.AutomationElement]::RootElement
$children = [Windows.Automation.TreeScope]::Children
$descendants = [Windows.Automation.TreeScope]::Descendants
$button = [Windows.Automation.ControlType]::Button
$edit = [Windows.Automation.ControlType]::Edit

function Wait-Ui([string] $Description, [scriptblock] $Read) {
    Write-Verbose "Waiting for $Description"
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 20) {
        if ($null -ne $script:app -and $script:app.HasExited) {
            throw "The test application exited with code $($script:app.ExitCode) while waiting for $Description."
        }
        try {
            $result = & $Read
            if ($null -ne $result -and $result -ne $false) { return $result }
        } catch [Windows.Automation.ElementNotAvailableException] { }
        Start-Sleep -Milliseconds 75
    }
    throw "Timed out waiting for $Description. Evidence is in $root."
}

function Ui-Condition([string] $Name = '', [Windows.Automation.ControlType] $Type = $null,
    [string] $Id = '') {
    $automation = [Windows.Automation.AutomationElement]
    $items = [Collections.Generic.List[Windows.Automation.Condition]]::new()
    $items.Add([Windows.Automation.PropertyCondition]::new($automation::ProcessIdProperty, $script:app.Id))
    if ($Name) { $items.Add([Windows.Automation.PropertyCondition]::new($automation::NameProperty, $Name)) }
    if ($Type) { $items.Add([Windows.Automation.PropertyCondition]::new($automation::ControlTypeProperty, $Type)) }
    if ($Id) { $items.Add([Windows.Automation.PropertyCondition]::new($automation::AutomationIdProperty, $Id)) }
    if ($items.Count -eq 1) { return $items[0] }
    return [Windows.Automation.AndCondition]::new($items.ToArray())
}

function Find-Window([string] $Name) {
    $condition = Ui-Condition -Name $Name -Type ([Windows.Automation.ControlType]::Window)
    Wait-Ui "window '$Name'" {
        $result = $desktop.FindFirst($children, $condition)
        if ($null -ne $result) { return $result }
        foreach ($parent in $desktop.FindAll($children, (Ui-Condition -Type ([Windows.Automation.ControlType]::Window)))) {
            $result = $parent.FindFirst($descendants, $condition)
            if ($null -ne $result) { return $result }
        }
    }
}

function Find-Ui([Windows.Automation.AutomationElement] $Parent, [string] $Name = '',
    [Windows.Automation.ControlType] $Type = $null, [string] $Id = '') {
    $condition = Ui-Condition -Name $Name -Type $Type -Id $Id
    Wait-Ui "control '$Name' ('$Id')" { $Parent.FindFirst($descendants, $condition) }
}

function Invoke-Ui([Windows.Automation.AutomationElement] $Element) {
    $Element.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
}

function Open-MenuItem([Windows.Automation.AutomationElement] $Window, [string] $Menu, [string] $Action) {
    $type = [Windows.Automation.ControlType]::MenuItem
    $item = Find-Ui $Window $Menu $type
    $item.GetCurrentPattern([Windows.Automation.ExpandCollapsePattern]::Pattern).Expand()
    $condition = Ui-Condition -Name $Action -Type $type
    $command = Wait-Ui "menu item '$Menu > $Action'" {
        $result = $item.FindFirst($descendants, $condition)
        if ($null -eq $result) { $result = $Window.FindFirst($descendants, $condition) }
        if ($null -ne $result -and -not $result.Current.IsOffscreen) { $result }
    }
    Invoke-Ui $command
}

function Send-Key([Windows.Automation.AutomationElement] $Element, [string] $Keys) {
    $Element.SetFocus()
    Wait-Ui 'keyboard focus in the isolated application' { $Element.Current.HasKeyboardFocus } | Out-Null
    if ([Windows.Automation.AutomationElement]::FocusedElement.Current.ProcessId -ne $script:app.Id) {
        throw 'Another application has keyboard focus.'
    }
    [Windows.Forms.SendKeys]::SendWait($Keys)
}

function Wait-Saved([Windows.Automation.AutomationElement] $Window) {
    $status = Ui-Condition -Id 'SaveStatus' -Type ([Windows.Automation.ControlType]::Text)
    Wait-Ui 'locally saved status' {
        $found = $Window.FindFirst($descendants, $status)
        $null -ne $found -and $found.Current.Name -like '*Saved locally*'
    } | Out-Null
}

function Assert-LastPage([Windows.Automation.AutomationElement] $Window) {
    $item = Find-Ui $Window $page ([Windows.Automation.ControlType]::ListItem)
    Wait-Ui 'previously open page to be selected' {
        $item.GetCurrentPattern([Windows.Automation.SelectionItemPattern]::Pattern).Current.IsSelected
    } | Out-Null
    Wait-Saved $Window
}

function Complete-FileDialog([string] $Title, [string] $Path, [switch] $Open) {
    $attempt = @{ Detail = 'Native discovery has not started.' }
    try {
        Wait-Ui "native dialog '$Title' for '$Path'" {
            $detail = ''
            $ready = [LocalWhiteboardNativeFileDialog]::TryComplete([uint32]$script:app.Id, $Title, $Path, [ref]$detail)
            $attempt.Detail = $detail
            $ready
        } | Out-Null
    } catch {
        throw ('{0} Native dialog check: {1}' -f $_.Exception.Message, $attempt.Detail)
    }
    Write-Verbose "Submitted native dialog '$Title'. $($attempt.Detail)"
    if (!$Open) {
        Wait-Ui "output '$Path'" { [IO.File]::Exists($Path) -and [IO.FileInfo]::new($Path).Length -gt 0 } | Out-Null
    }
}

function Export-Page([Windows.Automation.AutomationElement] $Window, [string] $Filename) {
    Open-MenuItem $Window 'File' 'Export PNG…'
    $options = Find-Window 'Export page as PNG'
    $resolution = Find-Ui $options 'Resolution' ([Windows.Automation.ControlType]::ComboBox)
    Send-Key $resolution '{HOME}'
    $selection = $resolution.GetCurrentPattern([Windows.Automation.SelectionPattern]::Pattern)
    Wait-Ui '96 DPI resolution' {
        @($selection.Current.GetSelection() | Where-Object { $_.Current.Name -eq '96 DPI' }).Count -gt 0
    } | Out-Null
    Invoke-Ui (Find-Ui $options 'Choose file' $button)
    $path = Join-Path $exports $Filename
    Complete-FileDialog 'Save PNG' $path
    return (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash
}

function Assert-EmbeddedPng([string] $Path) {
    $render = [Drawing.Bitmap]::new($Path)
    try {
        for ($x = [int]($render.Width / 3); $x -lt 2 * $render.Width / 3; $x += 6) {
            for ($y = [int]($render.Height / 3); $y -lt 2 * $render.Height / 3; $y += 6) {
                $pixel = $render.GetPixel($x, $y)
                if ($pixel.R -ge 225 -and $pixel.G -le 55 -and $pixel.B -ge 85 -and $pixel.B -le 115) {
                    return
                }
            }
        }
        throw 'The page render does not contain the embedded PNG.'
    } finally {
        $render.Dispose()
    }
}

function Edit-RetainedText([Windows.Automation.AutomationElement] $Window, [string] $Expected, [string] $Replacement = '') {
    $surface = Find-Ui $Window 'Drawing surface'
    Send-Key $surface '{ESC}'
    Send-Key $surface '^{RIGHT}'
    Send-Key $surface '{F2}'
    $dialog = Find-Window 'Edit text box'
    $field = Find-Ui $dialog 'Text' $edit
    $value = $field.GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern)
    if ($value.Current.Value -ne $Expected) {
        throw "The previous editable text was not retained. Got '$($value.Current.Value)'."
    }
    if ($Replacement) {
        $value.SetValue($Replacement)
        Invoke-Ui (Find-Ui $dialog 'Apply' $button)
        Wait-Saved $Window
    } else {
        Invoke-Ui (Find-Ui $dialog 'Cancel' $button)
    }
}

function Read-PackageHash([string] $Archive) {
    $actual = (Get-FileHash -LiteralPath $Archive -Algorithm SHA256).Hash
    if (Test-Path -LiteralPath "$Archive.sha256" -PathType Leaf) {
        $listed = ((Get-Content -LiteralPath "$Archive.sha256" -Raw).Trim() -split '\s+')[0]
        if ($actual -ne $listed) { throw "Checksum verification failed for '$Archive'." }
    }
    return $actual
}

function Read-PackageVersion([string] $Archive) {
    $filename = [IO.Path]::GetFileName($Archive)
    $match = [regex]::Match($filename, '^LocalWhiteboard-(?<version>\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)-win-x64\.zip$')
    if (!$match.Success) { throw "The ZIP filename must identify its release version: '$filename'." }
    return $match.Groups['version'].Value
}

function Install-Package([string] $Archive, [string] $Installation, [string] $ExpectedVersion) {
    Expand-Archive -LiteralPath $Archive -DestinationPath $Installation -Verbose:$false
    $files = @(Get-ChildItem -LiteralPath $Installation -Filter LocalWhiteboard.exe -Recurse -File)
    if ($files.Count -ne 1) { throw 'The ZIP must contain exactly one LocalWhiteboard.exe.' }
    $binary = $files[0]
    $productVersion = $binary.VersionInfo.ProductVersion
    if (($productVersion -split '\+', 2)[0] -cne $ExpectedVersion) {
        throw "The archive filename specifies $ExpectedVersion, but its executable reports '$productVersion'."
    }
    return $binary
}

function Start-Installed([IO.FileInfo] $Executable, [string] $Library) {
    $start = [Diagnostics.ProcessStartInfo]::new($Executable.FullName)
    $start.WorkingDirectory = $Executable.DirectoryName
    $start.ArgumentList.Add('--data-root')
    $start.ArgumentList.Add($Library)
    $script:app = [Diagnostics.Process]::Start($start)
}

function Stop-Installed([Windows.Automation.AutomationElement] $Window) {
    $Window.GetCurrentPattern([Windows.Automation.WindowPattern]::Pattern).Close()
    if (!$script:app.WaitForExit(15000) -or $script:app.ExitCode -ne 0) {
        throw 'The isolated application failed to close cleanly after saving.'
    }
}

function Remove-TestInstallation([string] $Target) {
    $resolved = (Resolve-Path -LiteralPath $Target).Path
    $parent = [IO.Path]::GetDirectoryName($resolved)
    if ($parent -ne $root -or $resolved -notin @($oldInstall, $newInstall)) {
        throw 'Refusing to remove a folder outside the two disposable installation folders.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
    if (Test-Path -LiteralPath $resolved) { throw 'The isolated installation folder was not removed.' }
}

New-Item -Path $exports -ItemType Directory -Force | Out-Null
try {
    $oldHash = Read-PackageHash $oldZip
    $newHash = Read-PackageHash $newZip
    $priorVersion = Read-PackageVersion $oldZip
    $targetVersion = Read-PackageVersion $newZip
    if ([semver]$targetVersion -le [semver]$priorVersion) {
        throw "The target version $targetVersion must be newer than $priorVersion."
    }
    $priorApp = Install-Package $oldZip $oldInstall $priorVersion
    $upgradedApp = Install-Package $newZip $newInstall $targetVersion
    $oldText = "Created as editable text in $priorVersion."
    $newText = "$targetVersion edited the original text. Existing editable content stayed available."
    Write-Host "$priorVersion ZIP SHA-256 $oldHash"
    Write-Host "$targetVersion ZIP SHA-256 $newHash"

    Start-Installed $priorApp $dataRoot
    $window = Find-Window 'Local Whiteboard'
    Invoke-Ui (Find-Ui $window '+ New notebook' $button)
    $dialog = Find-Window 'New notebook'
    (Find-Ui $dialog 'Notebook title' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($title)
    Invoke-Ui (Find-Ui $dialog 'Create' $button)
    $window = Find-Window "$title — Local Whiteboard"
    Wait-Saved $window
    Invoke-Ui (Find-Ui $window 'Add page' $button)
    $dialog = Find-Window 'Add page'
    (Find-Ui $dialog 'Page title' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue('Retained page')
    Invoke-Ui (Find-Ui $dialog 'Apply' $button)
    Assert-LastPage $window

    Open-MenuItem $window 'Insert' 'Text box…'
    $dialog = Find-Window 'Insert text box'
    (Find-Ui $dialog 'Text' $edit).GetCurrentPattern([Windows.Automation.ValuePattern]::Pattern).SetValue($oldText)
    Invoke-Ui (Find-Ui $dialog 'Insert' $button)
    Wait-Saved $window
    $imagePath = Join-Path $root 'Embedded.png'
    $image = [Drawing.Bitmap]::new(40, 32)
    $graphics = [Drawing.Graphics]::FromImage($image)
    try {
        $graphics.Clear([Drawing.Color]::FromArgb(238, 40, 100))
        $image.Save($imagePath, [Drawing.Imaging.ImageFormat]::Png)
    } finally {
        $graphics.Dispose()
        $image.Dispose()
    }
    Send-Key (Find-Ui $window 'Drawing surface') '{ESC}'
    $previousSelection = Ui-Condition -Name '1 selected'
    Wait-Ui 'the text selection to clear' { $null -eq $window.FindFirst($descendants, $previousSelection) } | Out-Null
    Open-MenuItem $window 'Insert' 'Image…'
    Complete-FileDialog 'Insert PNG or JPEG images' $imagePath -Open
    Find-Ui $window '1 selected' | Out-Null
    Wait-Saved $window
    Move-Item -LiteralPath $imagePath -Destination (Join-Path $root 'Source-image-moved.png')
    Open-MenuItem $window 'File' 'Export editable notebook…'
    $snapshot = Join-Path $exports "$priorVersion-original.lwb"
    Complete-FileDialog 'Export editable notebook' $snapshot
    $originalRender = Export-Page $window "$priorVersion-original.png"
    Assert-EmbeddedPng (Join-Path $exports "$priorVersion-original.png")
    Stop-Installed $window
    Write-Host "PASS $priorVersion created a saved notebook with editable text, an embedded PNG, and a portable snapshot"

    Start-Installed $upgradedApp $dataRoot
    $window = Find-Window "$title — Local Whiteboard"
    Assert-LastPage $window
    if ((Export-Page $window "$targetVersion-upgraded.png") -ne $originalRender) {
        throw 'The upgraded page rendered differently before any content edit.'
    }
    Edit-RetainedText $window $oldText $newText
    $upgradedRender = Export-Page $window "$targetVersion-upgraded-edited.png"
    if ($upgradedRender -eq $originalRender) { throw 'Editing the existing text did not change its page render.' }
    Stop-Installed $window
    Write-Host "PASS $targetVersion opened the same library, restored the page, matched the original PNG, and edited the original textbox"

    $managed = @(Get-ChildItem -LiteralPath $dataRoot -Filter 'notebook.db' -Recurse -File)
    if ($managed.Count -ne 1) { throw 'The test did not find its original managed database.' }
    $beforeRemove = (Get-FileHash -LiteralPath $managed[0].FullName -Algorithm SHA256).Hash
    Remove-TestInstallation $oldInstall
    Remove-TestInstallation $newInstall
    $afterRemove = (Get-FileHash -LiteralPath $managed[0].FullName -Algorithm SHA256).Hash
    if ($afterRemove -ne $beforeRemove) { throw 'Removing program files changed the separate managed notebook.' }

    $upgradedApp = Install-Package $newZip $newInstall $targetVersion
    Start-Installed $upgradedApp $dataRoot
    $window = Find-Window "$title — Local Whiteboard"
    Assert-LastPage $window
    if ((Export-Page $window "$targetVersion-reinstalled.png") -ne $upgradedRender) {
        throw 'The reinstalled app did not reproduce the edited page.'
    }
    Edit-RetainedText $window $newText $reinstallText
    $reinstalledRender = Export-Page $window "$targetVersion-reinstalled-edited.png"
    if ($reinstalledRender -eq $upgradedRender) { throw 'The reinstalled notebook could not be edited.' }
    Stop-Installed $window
    Write-Host "PASS Removed both programs without changing the managed database, reinstalled $targetVersion, and edited the retained text again"

    Start-Installed $upgradedApp $importRoot
    $window = Find-Window 'Local Whiteboard'
    Invoke-Ui (Find-Ui $window 'Import notebook' $button)
    Complete-FileDialog 'Import an editable notebook' $snapshot -Open
    $window = Find-Window "$title — Local Whiteboard"
    Assert-LastPage $window
    if ((Export-Page $window "$targetVersion-imported-$priorVersion.png") -ne $originalRender) {
        throw "The $priorVersion snapshot rendered differently after import into the separate $targetVersion library."
    }
    Edit-RetainedText $window $oldText "Edited the portable $priorVersion copy in a second $targetVersion library."
    Stop-Installed $window
    Write-Host "PASS The $priorVersion portable snapshot retained editable content and asset rendering in a separate $targetVersion library"

    [ordered]@{
        PriorPackageSha256 = $oldHash
        UpgradedPackageSha256 = $newHash
        PriorVersion = $priorVersion
        TargetVersion = $targetVersion
        ManagedNotebookId = $managed[0].Directory.Name
        OriginalPngSha256 = $originalRender
        UpgradedEditedPngSha256 = $upgradedRender
        ReinstalledEditedPngSha256 = $reinstalledRender
        DatabaseSha256DuringUninstall = $afterRemove
    } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $exports 'Upgrade-results.json')
    Write-Host "Upgrade and reinstall checks finished. Evidence: $exports"
} finally {
    if ($null -ne $script:app -and !$script:app.HasExited) {
        $script:app.CloseMainWindow() | Out-Null
        if (!$script:app.WaitForExit(1500)) {
            $script:app.Kill()
            $script:app.WaitForExit(5000) | Out-Null
        }
    }
}
