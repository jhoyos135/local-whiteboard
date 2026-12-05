#requires -Version 7.2
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Package,
    [string] $Dotnet = 'dotnet',
    [string] $OutputDirectory,
    [ValidateRange(1, 99)] [int] $Revision = 1
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true

if (!$IsWindows -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne [Runtime.InteropServices.Architecture]::X64) {
    throw 'Build the pen-check kit on Windows x64.'
}

function Assert-X64Executable([string] $Path) {
    $reader = [IO.BinaryReader]::new([IO.File]::OpenRead($Path))
    try {
        if ($reader.BaseStream.Length -lt 64 -or $reader.ReadUInt16() -ne 0x5A4D) {
            throw "The release executable is not a Windows PE file: $Path"
        }
        $reader.BaseStream.Position = 0x3C
        $header = [long] $reader.ReadUInt32()
        if ($header -lt 64 -or $header + 6 -gt $reader.BaseStream.Length) {
            throw "The release executable has an invalid PE header: $Path"
        }
        $reader.BaseStream.Position = $header
        if ($reader.ReadUInt32() -ne 0x00004550 -or $reader.ReadUInt16() -ne 0x8664) {
            throw "The release executable must target Windows x64: $Path"
        }
    } finally {
        $reader.Dispose()
    }
}

$root = Split-Path -Parent $PSScriptRoot
$source = Get-Item -LiteralPath $Package
if ($source.PSIsContainer -or $source.Extension -ne '.zip') {
    throw 'Supply an existing Local Whiteboard Windows release ZIP through -Package.'
}
$packageHash = (Get-FileHash -LiteralPath $source.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
$sourceSidecar = $source.FullName + '.sha256'
if (Test-Path -LiteralPath $sourceSidecar -PathType Leaf) {
    $record = (Get-Content -LiteralPath $sourceSidecar -Raw).Trim()
    if ($record -notmatch '^(?<sha256>[0-9a-fA-F]{64})(?:[ \t]+[^\r\n]+)?$' -or $Matches.sha256 -ne $packageHash) {
        throw "The release SHA-256 does not match its sidecar: $sourceSidecar"
    }
}

if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $root 'artifacts'
}
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory)
$kitName = "$($source.BaseName)-pen-check"
if ($Revision -gt 1) { $kitName += "-r$Revision" }
$destination = Join-Path $output "$kitName.zip"
$harness = Join-Path $root 'tests/LocalWhiteboard.PenCheck/LocalWhiteboard.PenCheck.csproj'
$performance = Join-Path $root 'tests/LocalWhiteboard.Performance/LocalWhiteboard.Performance.csproj'
$guide = Join-Path $root 'docs/PEN_CHECK.md'
$checklist = Join-Path $root 'docs/ACCEPTANCE.md'
$specification = Join-Path $root 'WHITEBOARD_SPEC.md'
foreach ($document in $guide, $checklist, $specification) {
    if (!(Test-Path -LiteralPath $document -PathType Leaf)) {
        throw "The kit requires this documentation file: $document"
    }
}

$scratchParent = (Resolve-Path -LiteralPath ([IO.Path]::GetTempPath())).Path.TrimEnd('\', '/')
$scratch = Join-Path $scratchParent "LocalWhiteboard.PenCheck.$([Guid]::NewGuid().ToString('N'))"
$unpack = Join-Path $scratch 'Release'
$build = Join-Path $scratch 'Build'
$kit = Join-Path $scratch 'Kit'
$kitDocs = Join-Path $kit 'docs'
$app = Join-Path $kit 'App'
$fixture = Join-Path $kit 'Fixture'
$archive = Join-Path $scratch "$kitName.zip"

Push-Location $root
try {
    New-Item -ItemType Directory -Path $unpack, $app, $kitDocs | Out-Null
    Copy-Item -LiteralPath $guide, $checklist -Destination $kitDocs
    Copy-Item -LiteralPath $specification -Destination $kit
    $readme = (Get-Content -LiteralPath $guide -Raw).Replace('(ACCEPTANCE.md)', '(docs/ACCEPTANCE.md)')
    Set-Content -LiteralPath (Join-Path $kit 'README.md') -Value $readme -Encoding utf8 -NoNewline
    [IO.Compression.ZipFile]::ExtractToDirectory($source.FullName, $unpack)
    $executables = @(Get-ChildItem -LiteralPath $unpack -Filter 'LocalWhiteboard.exe' -File -Recurse)
    if ($executables.Count -ne 1) {
        throw 'The release ZIP must contain exactly one LocalWhiteboard.exe.'
    }
    Assert-X64Executable $executables[0].FullName
    $releaseApp = $executables[0].DirectoryName

    $exactBinaries = @(
        'LocalWhiteboard.dll'
        'LocalWhiteboard.Core.dll'
        'LocalWhiteboard.Storage.dll'
        'PresentationCore.dll'
        'wpfgfx_cor3.dll'
    )
    $binaries = [ordered]@{}
    foreach ($name in $exactBinaries) {
        $releaseBinary = Join-Path $releaseApp $name
        if (!(Test-Path -LiteralPath $releaseBinary -PathType Leaf)) {
            throw "The release ZIP is missing $name."
        }
        $binaries[$name] = (Get-FileHash -LiteralPath $releaseBinary -Algorithm SHA256).Hash.ToLowerInvariant()
    }

    $publishArguments = @(
        'publish', $harness, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true'
        '--artifacts-path', $build, '-o', $app
        "-p:PackagedApplicationPath=$releaseApp"
        "-p:NuGetLockFilePath=$(Join-Path $build 'PenCheck.packages.lock.json')"
    )
    & $Dotnet @publishArguments
    if ($LASTEXITCODE -ne 0) { throw 'Publishing the self-contained pen-check harness failed.' }

    foreach ($name in $exactBinaries) {
        $publishedBinary = Join-Path $app $name
        if (!(Test-Path -LiteralPath $publishedBinary -PathType Leaf) -or
            (Get-FileHash -LiteralPath $publishedBinary -Algorithm SHA256).Hash -ne $binaries[$name]) {
            throw "The published pen-check kit did not retain the exact release bytes for $name."
        }
    }
    foreach ($name in 'LocalWhiteboard.PenCheck.exe', 'hostfxr.dll', 'coreclr.dll', 'e_sqlite3.dll') {
        if (!(Test-Path -LiteralPath (Join-Path $app $name) -PathType Leaf)) {
            throw "The self-contained pen-check kit is missing $name."
        }
    }
    Assert-X64Executable (Join-Path $app 'LocalWhiteboard.PenCheck.exe')

    $releaseLicenses = Join-Path $releaseApp 'licenses'
    if (Test-Path -LiteralPath $releaseLicenses -PathType Container) {
        Copy-Item -LiteralPath $releaseLicenses -Destination $app -Recurse
    }

    & $Dotnet restore $performance --locked-mode --artifacts-path $build
    if ($LASTEXITCODE -ne 0) { throw 'Restoring the reference workload generator failed.' }
    & $Dotnet run --project $performance -c Release --no-restore --artifacts-path $build -- --prepare $fixture
    if ($LASTEXITCODE -ne 0) { throw 'Preparing the reference notebook failed.' }

    $fixtureManifest = Join-Path $fixture 'reference-workload.json'
    if (!(Test-Path -LiteralPath $fixtureManifest -PathType Leaf)) {
        throw 'The fixture generator did not produce reference-workload.json.'
    }
    $workload = Get-Content -LiteralPath $fixtureManifest -Raw | ConvertFrom-Json
    $referenceId = [Guid]::Empty
    if (![Guid]::TryParseExact([string] $workload.NotebookId, 'D', [ref] $referenceId)) {
        throw 'The fixture manifest does not identify a reference notebook.'
    }
    $referenceEntry = "Fixture/Data/Notebooks/$($referenceId.ToString('D'))/notebook.db"
    $referenceDatabase = Join-Path $kit $referenceEntry
    if (!(Test-Path -LiteralPath $referenceDatabase -PathType Leaf)) {
        throw "The fixture is missing its reference database: $referenceEntry"
    }
    [ordered]@{
        ReleaseArchive = $source.Name
        ReleaseSha256 = $packageHash
        RecorderRevision = $Revision
        BinariesSha256 = $binaries
        FixtureManifestSha256 = (Get-FileHash -LiteralPath $fixtureManifest -Algorithm SHA256).Hash.ToLowerInvariant()
        ReferenceNotebookDatabase = $referenceEntry
        ReferenceNotebookDatabaseSha256 = (Get-FileHash -LiteralPath $referenceDatabase -Algorithm SHA256).Hash.ToLowerInvariant()
    } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath (Join-Path $kit 'kit-manifest.json') -Encoding utf8

    [string[]] $files = [IO.Directory]::GetFiles($kit, '*', [IO.SearchOption]::AllDirectories)
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $zip = [IO.Compression.ZipFile]::Open($archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $entryName = [IO.Path]::GetRelativePath($kit, $file).Replace('\', '/')
            $entry = $zip.CreateEntry($entryName, [IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $inputStream = [IO.File]::OpenRead($file)
            try {
                $content = $entry.Open()
                try { $inputStream.CopyTo($content) } finally { $content.Dispose() }
            } finally { $inputStream.Dispose() }
        }
    } finally {
        $zip.Dispose()
    }

    New-Item -ItemType Directory -Path $output -Force | Out-Null
    Move-Item -LiteralPath $archive -Destination $destination -Force
    $kitHash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$destination.sha256" -Value "$kitHash  $kitName.zip" -Encoding ascii
    Get-Item -LiteralPath $destination, "$destination.sha256"
} finally {
    Pop-Location
    if (Test-Path -LiteralPath $scratch -PathType Container) {
        $resolved = (Resolve-Path -LiteralPath $scratch).Path
        if ((Split-Path -Parent $resolved) -eq $scratchParent -and
            (Split-Path -Leaf $resolved) -match '^LocalWhiteboard\.PenCheck\.[0-9a-f]{32}$') {
            Remove-Item -LiteralPath $resolved -Recurse -Force
        }
    }
}
