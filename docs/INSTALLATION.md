# Installation and upgrades

## Install

1. On a supported Windows 11 x64 PC, copy the release ZIP and its `.sha256` file to the PC. The package is a portable folder.
2. Optionally verify the download in PowerShell. Run `Get-FileHash -Algorithm SHA256` with the path to the release ZIP and compare the result with the supplied checksum.
3. In File Explorer, right-click the ZIP and choose **Extract All**. Keep the extracted files together in a folder where you have write access, such as `%LOCALAPPDATA%\Programs\LocalWhiteboard`.
4. Run **LocalWhiteboard.exe** inside the extracted folder. For quicker access, create a shortcut to the executable.

This preview is unsigned, so Windows can show a publisher or reputation prompt. Use the package you obtained from the project and verify its checksum. You need no separate .NET installation, SQLite installation, administrator account, internet connection, or login.

## Upgrade

1. Export or make a manual backup of important notebooks and close all Local Whiteboard windows. Check that the last editing session shows **Saved locally**.
2. Extract the new package to a separate application folder. Start the new executable and check that the library and edited content open. Repoint your shortcut to the newer version.
3. Keep the previous app folder until you've checked your notebooks. The app creates an independent backup before a supported SQLite schema migration. If you need to return to a version that cannot read the newer schema, keep the current files and use a pre-upgrade snapshot with the older version.

The library is under `%LOCALAPPDATA%\LocalWhiteboard`, separate from the application folder. Run one copy per data folder. The release uses a single Windows x64 package.

Preview 18 upgrades existing notebook databases to store the page layout. Previous pages retain their paper dimensions and editable objects. Preview 17 can still use a pre-upgrade snapshot. Use Preview 18 or later for snapshots saved with the new format.

## Remove

Close the app and remove its extracted application folder and shortcuts. Your notebook files, settings, and backups stay in `%LOCALAPPDATA%\LocalWhiteboard`. Remove that separate data folder only if you intend to erase your local notebooks and backups and have verified any copies you want to retain.
