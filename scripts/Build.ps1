#requires -Version 7.2
[CmdletBinding()]
param(
    [string] $Dotnet = 'dotnet',
    [string] $OutputDirectory,
    [switch] $Verify,
    [switch] $Stress
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$root = [System.IO.Path]::GetFullPath((Split-Path -Parent $PSScriptRoot))
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) {
    $OutputDirectory = Join-Path $root 'artifacts'
}
$output = [System.IO.Path]::GetFullPath($OutputDirectory)
$app = Join-Path $root 'src/LocalWhiteboard/LocalWhiteboard.csproj'
$solution = Join-Path $root 'LocalWhiteboard.slnx'
[xml] $project = Get-Content -LiteralPath $app -Raw
$version = [string] $project.Project.PropertyGroup.Version
$rid = 'win-x64'
$releaseName = "LocalWhiteboard-$version-$rid"
$destination = Join-Path $output "$releaseName.zip"
$workRoot = Join-Path ([System.IO.Path]::GetTempPath()) "LocalWhiteboard.Build.$([Guid]::NewGuid().ToString('N'))"
$publishDirectory = Join-Path $workRoot $releaseName
$archive = Join-Path $workRoot "$releaseName.zip"
$buildDirectory = Join-Path $workRoot 'build'

Push-Location $root
try {
    & $Dotnet --version
    & $Dotnet restore $solution --artifacts-path $buildDirectory --locked-mode
    if ($Verify -or $Stress) {
        & $Dotnet build $solution -c Release --artifacts-path $buildDirectory --no-restore
        & $Dotnet run --project tests/LocalWhiteboard.Core.Checks -c Release --artifacts-path $buildDirectory --no-build
        & $Dotnet run --project tests/LocalWhiteboard.Storage.Checks -c Release --artifacts-path $buildDirectory --no-build
        & $Dotnet run --project tests/LocalWhiteboard.BoardChecks -c Release --artifacts-path $buildDirectory --no-build -- --benchmark
        & $Dotnet run --project tests/LocalWhiteboard.PrintChecks -c Release --artifacts-path $buildDirectory --no-build
        if ($Stress) {
            & $Dotnet run --project tests/LocalWhiteboard.Storage.Checks -c Release --artifacts-path $buildDirectory --no-build -- --stress
        }
    }
    New-Item -ItemType Directory -Path $publishDirectory, $output -Force | Out-Null
    $publishArguments = @('publish', $app, '-c', 'Release', '-r', $rid, '--self-contained', 'true',
        '--no-restore', '--artifacts-path', $buildDirectory, '-o', $publishDirectory,
        '-p:ContinuousIntegrationBuild=true', '-p:DebugType=None', '-p:DebugSymbols=false', "-p:PathMap=$root=/_/")
    & $Dotnet @publishArguments

    $requiredFiles = 'LocalWhiteboard.exe', 'coreclr.dll', 'PresentationFramework.dll', 'e_sqlite3.dll'
    foreach ($name in $requiredFiles) {
        if (!(Test-Path -LiteralPath (Join-Path $publishDirectory $name) -PathType Leaf)) {
            throw "Published package is missing $name."
        }
    }
    Copy-Item -LiteralPath (Join-Path $root 'docs'), (Join-Path $root 'licenses') -Destination $publishDirectory -Recurse
    Copy-Item -LiteralPath (Join-Path $root 'README.md'), (Join-Path $root 'WHITEBOARD_SPEC.md') -Destination $publishDirectory
    [string[]] $files = [System.IO.Directory]::GetFiles($publishDirectory, '*', [System.IO.SearchOption]::AllDirectories)
    [Array]::Sort($files, [StringComparer]::Ordinal)
    $zip = [System.IO.Compression.ZipFile]::Open($archive, [System.IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($file in $files) {
            $entryName = "$releaseName/" + [System.IO.Path]::GetRelativePath($publishDirectory, $file).Replace('\', '/')
            $entry = $zip.CreateEntry($entryName, [System.IO.Compression.CompressionLevel]::Optimal)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $inputFile = [System.IO.File]::OpenRead($file)
            try {
                $entryStream = $entry.Open()
                try { $inputFile.CopyTo($entryStream) } finally { $entryStream.Dispose() }
            } finally { $inputFile.Dispose() }
        }
    } finally { $zip.Dispose() }

    Move-Item -LiteralPath $archive -Destination $destination -Force
    $hash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath "$destination.sha256" -Value "$hash  $releaseName.zip" -Encoding ascii
    Get-Item -LiteralPath $destination, "$destination.sha256"
} finally {
    Pop-Location
    $expectedParent = [System.IO.Path]::GetFullPath([System.IO.Path]::GetTempPath()).TrimEnd('\', '/')
    if ((Split-Path -Parent $workRoot) -eq $expectedParent -and (Split-Path -Leaf $workRoot) -like 'LocalWhiteboard.Build.*' -and
        (Test-Path -LiteralPath $workRoot)) {
        Remove-Item -LiteralPath $workRoot -Recurse -Force
    }
}
