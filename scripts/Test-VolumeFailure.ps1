#Requires -Version 5.1
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $VolumeRoot,
    [Parameter(Mandatory)] [string] $ChecksExecutable,
    [Parameter(Mandatory)] [string] $EvidenceDirectory
)

$ErrorActionPreference = 'Stop'
$drive = [IO.Path]::GetFullPath($VolumeRoot)
$system = [IO.Path]::GetPathRoot([Environment]::SystemDirectory)
$temporary = [IO.Path]::GetPathRoot([IO.Path]::GetTempPath())
if ($drive -notmatch '^[a-z]:\\$' -or $drive -eq $system -or $drive -eq $temporary) {
    throw 'Specify an independent disposable drive letter, never the system or TEMP volume.'
}
$volume = [IO.DriveInfo]::new($drive)
if (!$volume.IsReady -or $volume.VolumeLabel -ne 'LWBFAIL' -or $volume.DriveFormat -notin @('NTFS', 'FAT32') -or
    $volume.TotalSize -lt 64MB -or $volume.TotalSize -gt 192MB -or $volume.DriveType -notin @('Fixed','Removable')) {
    throw 'Use a mounted empty 64 to 192 MiB local FAT32 or NTFS volume labeled LWBFAIL. This script does not mount or format a drive.'
}

$evidence = [IO.Path]::GetFullPath($EvidenceDirectory)
$evidenceDrive = [IO.Path]::GetPathRoot($evidence)
if ($evidenceDrive -notmatch '^[a-z]:\\$' -or $evidenceDrive -eq $drive) {
    throw 'Choose a scratch log destination on a different local volume.'
}
$check = (Resolve-Path -LiteralPath $ChecksExecutable).Path
if ((Split-Path -Leaf $check) -ne 'LocalWhiteboard.Storage.Checks.exe') {
    throw 'Supply the Windows self-contained LocalWhiteboard.Storage.Checks executable.'
}
foreach ($file in @('coreclr.dll', 'e_sqlite3.dll')) {
    if (!(Test-Path -LiteralPath (Join-Path (Split-Path -Parent $check) $file) -PathType Leaf)) {
        throw "The checks executable must be self-contained. Missing $file."
    }
}
[IO.Directory]::CreateDirectory($evidence) | Out-Null
$log = Join-Path $evidence ('volume-failure-' + [Guid]::NewGuid().ToString('N') + '.log')
$os = Get-CimInstance Win32_OperatingSystem
Set-Content -LiteralPath $log -Encoding UTF8 -Value "Windows $($os.Caption), build $($os.BuildNumber), $($os.OSArchitecture). PowerShell $($PSVersionTable.PSVersion)."
try {
    $ErrorActionPreference = 'Continue'
    & $check --volume-full $drive $evidence 2>&1 | ForEach-Object {
        $line = $_.ToString()
        Add-Content -LiteralPath $log -Encoding UTF8 -Value $line
        Write-Host $line
    }
    $result = $LASTEXITCODE
} finally { $ErrorActionPreference = 'Stop' }
Write-Host "Volume evidence log: $log"
if ($result -ne 0) { throw "Volume evidence executable failed with exit code $result. See '$log'." }
