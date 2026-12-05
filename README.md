# Local Whiteboard

Local Whiteboard is an offline Windows app for handwriting, drawing, and organizing notebooks. New notebooks open on a white canvas that fills the workspace and pans in any direction. You can also use Letter or A4 pages with blank, ruled, grid, or dotted backgrounds.

![Local Whiteboard Canvas showing a route diagram, editable notes, and highlighting](docs/images/canvas.png)

## What you can do

- Write with a pressure-sensitive pen or a mouse. Adjust ink color, width, and smoothing, mark up with a highlighter, and erase parts of a stroke or whole strokes.
- Drag text, images, and shapes directly with the mouse. Press **V** to select ink or show resize and rotation handles. Import PNG and JPEG files by dropping them onto the canvas.
- Organize notebooks and pages with thumbnails, search, duplication, and Trash. Reopen the last page at its saved zoom and position.
- Save editable notebooks locally in SQLite, restore backups, share standalone `.lwb` copies, and export the visible canvas or a paper page as PNG or through Windows printing.

![Local Whiteboard Library showing a populated list of sample notebooks](docs/images/library.png)

## Build and run on Windows

To build the preview, use Windows 11 x64, PowerShell 7.2 or later, and the [.NET 10.0.404 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). The first restore uses NuGet or an equivalent local package cache. The build pins dependency versions in `packages.lock.json` and the SDK in `global.json`.

```powershell
pwsh -File scripts/Build.ps1 -Verify
```

The build writes a self-contained Windows x64 ZIP and a SHA-256 checksum to `artifacts`. Extract the ZIP and run **LocalWhiteboard.exe**. The package includes the .NET Desktop Runtime and SQLite. It runs without an account, internet connection, or development tools. Notebook data is stored separately in `%LOCALAPPDATA%\LocalWhiteboard`.

Add `-Stress` to include the million-point storage test. Use `-Dotnet` to point to an SDK in a private folder or `-OutputDirectory` to change the build destination. The build uses a fixed ZIP entry order and timestamps.

## Test and learn more

The core, storage, and WPF checks can also run independently.

```powershell
dotnet restore LocalWhiteboard.slnx --locked-mode
dotnet run --project tests/LocalWhiteboard.Core.Checks -c Release
dotnet run --project tests/LocalWhiteboard.Storage.Checks -c Release -- --stress
dotnet run --project tests/LocalWhiteboard.BoardChecks -c Release -- --benchmark
```

- [User guide and keyboard shortcuts](docs/USER_GUIDE.md)
- [Installation, upgrade, and removal](docs/INSTALLATION.md)
- [Backups and recovery](docs/RECOVERY.md)
- [Acceptance procedures](docs/ACCEPTANCE.md) and [verification results](docs/VERIFICATION.md)
- [Specification](WHITEBOARD_SPEC.md), [known limitations](docs/KNOWN_LIMITATIONS.md), and [dependency notices](licenses/README.md)

This is a Windows x64 preview. Physical pen and palm behavior and the 60 Hz displayed-frame target still need hands-on verification.
