# Release acceptance checklist

Use the self-contained candidate archive for end-to-end checks. Record the file name, SHA-256 checksum, release version, date, tester, and result. Use disposable Windows profiles and test notebooks for destructive cases. The release gates and workloads are defined in [WHITEBOARD_SPEC.md](../WHITEBOARD_SPEC.md).

## Device record

Record two physical setups: a named Surface-class Windows device with its touch display and pen, and a named external drawing tablet connected to a Windows system. For each, record the Windows build and CPU architecture, device and driver versions, pen model, Windows Ink setting, screen resolution and refresh rate, display scaling, CPU, RAM, and storage. In **Help > Keyboard and tools**, record which digitizer capabilities the application reports after a stroke. Record which hardware inputs you actually exercise if a device lacks touch, inversion, a barrel button, or pressure.

| Gate | Reproduction and required evidence |
|---|---|
| Real handwriting | On each pen device, write small cursive for at least ten minutes. Include a tight diagram, lines in several directions, fast marks, dots, pauses, corners, and light-to-heavy pressure ramps. Compare wet ink to the committed page and reopen it. Inspect for missing or duplicate strokes, accidental joins, or a visible shape or thickness change on lift. Test default smoothing, zero smoothing, and a higher setting. Record a short video and save the editable notebook. |
| Pen hardware controls | Verify hover produces no ink. Try the barrel button and inverted pen if reported. Change focus mid-stroke with Alt+Tab, move out of the window, suspend and resume, and disconnect or switch the external device. Confirm each supported operation preserves valid contact samples and the next gesture starts separately. Repeat with mouse to establish comparable ordinary functionality. |
| Palm and touch | With default settings, rest a palm while beginning and continuing strokes, changing position, hovering within range, and lifting. Repeat with left and right hands. Require no unexpected ink or camera movement. Move the pen out of range, lift the palm, then test two-finger pan and pinch. Begin a touch gesture then bring the pen into range. Repeat with **Touch navigation** disabled and **Finger drawing** enabled, recording the observed behavior separately for each setting. |
| Latency | Instrument pen packet arrival and render submission on the reference build with high-resolution monotonic timestamps. Record enough samples for a stable p95, the stroke count, and how the submission boundary was identified. Require p95 under 16 ms. Separately use a camera at 240 fps or higher to observe the tip and nearby display simultaneously. For each of at least 50 randomized contact starts, count frames from first contact to first visible ink and compute p95 in milliseconds. Target p95 at or below 50 ms. Record camera rate, temporal resolution, display settings, and sample count. |
| Frame pacing | Use presentation timestamps on the reference 60 Hz display while drawing, panning, and zooming pages in the workload below. Compare p95 to 16.7 ms. Report median, p95, p99, maximum, and the number of stalls above 50 ms, along with what occurred during each stall. |
| Coordinates | At 100%, 150%, and 200% Windows scaling, draw through visible targets, select and drag that content, use partial erasing, and export the page. Test at both zoom limits (10% and 800%) and fit-page. Move the window between displays with different scalings. Require consistent page coordinates for drawing, selection, erasing, and export. Compare saved object coordinates and PNG output after reopen. |
| Unlimited canvas and direct dragging | Create a new notebook and verify the white canvas reaches every edge of the editor. Drag unselected text with the mouse, undo, and redo. Pan beyond the paper area, insert content, and reopen with the same viewport and editable objects. Verify a visible-area PNG and print preview. Upgrade an older paper notebook and verify its layout, original objects, and separately restorable pre-upgrade snapshot. |
| Editable round trip | Make a notebook containing all four backgrounds, both sizes and orientations, ink with pressure, overlapping highlighter, all shapes, styled text, and transparent and opaque images. Transform, lock, reorder, and reopen. Check editable data and z-order, not just resemblance to the exported PNG. Reopen the same notebook at its saved page and viewport. |
| Undo and redo | Split overlapping strokes in one gesture, transform mixed objects, duplicate a page, reorder pages, delete a page, paste from another page, and verify each action has a coherent undo and redo. Invoke undo across pages and check navigation. Reopen to verify undone and redone results were saved. |
| Crash and recover | Repeatedly terminate a dedicated test process after an acknowledged edit, during a long stroke, during finalization, during an image import, during a notebook duplication, during active writes, and during backup creation. Record the last displayed save state and what the reopen recovered. Check that complete pending chunks are offered, that they blend into the expected stacking order if restored, and that repeated recovery produces no duplicate stroke. Check database integrity and verify the last completed backup. |
| Failure states | In an isolated profile, exhaust a small test volume, revoke access to a destination, disconnect a backup target, and exercise a failing migration on a copied fixture. Verify save and backup messages distinguish these failures. Check that retry and a writable recovery export work, that input remains responsive, and that the prior acknowledged database or snapshot stays intact. |
| Backup and restore | Create a manual backup while the notebook is open, verify automatic rotation on disposable fixtures, and restore a snapshot to a separate notebook. Compare original and recovered identities and data, including images. Simulate damaged data and verify that the damage is reported and the original file remains available. |
| Offline install and portability | With networking disabled on clean supported Windows, install using only the complete local archive. Launch without an SDK, create and edit a notebook, export a PNG and an `.lwb`, close, then reopen. Transfer the `.lwb` to a second offline installation and verify continued editing. Exercise update and uninstall and confirm the notebook remains available after reinstalling. Record OS, architecture, and package checksum for each installation. |
| Printing | Use the app’s preview with both Letter and A4. Print portrait and landscape through a locally installed Windows printer. Check 1:1 dimensions with Actual size and on matched borderless media with Fit. Check that Fit keeps edge marks visible within printer margins or on a smaller selected sheet. Compare clipping, fonts, and transparency to the page, and record the printer model and scaling settings. |
| Accessibility | Use keyboard-only controls to navigate the library and toolbar, add paper and a shape, edit text, save, and export. Check menu focus and dialogs, show a save error, and check that controls and the error are announced by Narrator. Change to a Windows contrast theme while the app is open and repeat keyboard navigation and save/error checks. |

## Workload and evidence

- The typical fixture is a 100-page notebook with a representative page of 2,000 strokes averaging 100 points, ten decoded images around 2 megapixels each, and 100 other objects. The stress fixture has 10,000 strokes and one million points on one page. Keep the fixtures and record how their data were generated.
- Measure time to a usable library from a cold process, time to a typical cached page, and edit completion to durable save acknowledgment. The specification targets two seconds, 500 ms, and one second respectively on reference storage. Record working-set changes when visiting only a few pages. Check that the remaining full scenes have not been loaded into memory.
- Capture the build ID, fixture hash, OS and device record, trial counts, logs, measurements, and any notebook or video evidence. Keep developer-only profilers and test fixtures out of the user’s release installation. Keep untaken physical checks visible in the release report.

The automated core checks exercise geometry, pressure and optional sample data, smoothing, history, versioned payload validation, and image integrity. Run `dotnet run --project tests/LocalWhiteboard.Core.Checks -c Release --no-launch-profile` from a source checkout with the SDK installed. Core timings cover the computational operation only. The physical pen, palm, and display gates require the device tests above.

Use the separate [hardware pen check kit](PEN_CHECK.md) to capture native Windows pen packet and WPF submission timings in the release editor on the reference workload. Build the kit with `pwsh -File scripts/Build-PenCheck.ps1 -Package <release ZIP>`. Keep the timing report and device record alongside any separately captured high-speed video.

To verify real Windows DPI routing with synthetic pen input, set a test desktop to 100%, 150%, or 200% scaling. Run `dotnet run --project tests/LocalWhiteboard.BoardChecks -c Release -- --desktop-dpi 96`, substituting `144` or `192` for the other scales. The check verifies the native window DPI, routes input into its own visible window at 10%, 100%, 800%, and fit-page, and compares editable coordinates and raster output after reopening through SQLite. It creates an isolated library below `%TEMP%` and prints its location.

For a Windows compositor timing run, create a fresh reference fixture under `%TEMP%` with `dotnet run --project tests/LocalWhiteboard.Performance -c Release -- --prepare <fixture-folder>`. Close overlapping windows on an unlocked desktop and run `dotnet run --project tests/LocalWhiteboard.PresentationChecks -c Release -- <extracted-exe> <fixture-folder>`. The harness sends input to its own test window, checks changed pixels within the board, and reports median, p95, p99, maximum, stalls, coalesced frames, and capture losses. It writes timestamps and counters without saving screenshots. These desktop-image intervals help diagnose frame pacing. Use a separate high-speed camera for physical pen-to-visible-ink timing.

To measure the same workload on unlimited pages, add `--canvas` after the fixture folder in the `--prepare` command. The presentation check verifies the matching fit control and records the page layout in its trace. Prepare a new fixture for each run or copy a fresh fixture before opening it to compare multiple builds against identical data.

Add `--display-clock` to the compositor run to record the DWM refresh period and return intervals from the output's Windows vblank wait alongside changed-frame timing. The app frames, capture coalescing counters, and display clock measurements remain separate in the evidence record.

Run the packaged UI smoke from an unlocked English-language Windows desktop after extracting the release ZIP. It uses a disposable library below `%TEMP%` and leaves its test data and exports there for inspection. Use a separate desktop session if the app's dialogs would interrupt other work. The script opens the in-app print preview. To exercise the Windows printing path, choose **Print** there and send a copy to a local printer or to a scratch file with **Microsoft Print to PDF**.

```powershell
pwsh -MTA -File scripts/Test-App.ps1 -Executable C:\path\to\LocalWhiteboard.exe
```

To exercise damaged-checkpoint recovery in the packaged app, create a new fixture below `%TEMP%` with `dotnet run --project tests/LocalWhiteboard.Storage.Checks -c Release -- --prepare-recovery-ui <fixture-folder>`. Run the smoke script with `-RecoveryFixture <fixture-folder>`, then use the same storage check project with `--inspect-recovery-ui <fixture-folder>` to verify the committed stroke counts and retained diagnostic record.

For the packaged save-failure path, prepare a new fixture below `%TEMP%` using the same project's `--prepare-save-ui <fixture-folder>` option. Pass `-SaveFailureFixture <fixture-folder> -StorageChecks <built-storage-checks-exe>` to the smoke script. It locks that fixture database, checks that the failure is surfaced, and compares the editable recovery copy to the notebook after retry.

To repeat the Windows filesystem-full check, mount an empty disposable 64–192 MiB FAT32 or NTFS volume labeled `LWBFAIL`. Publish `tests/LocalWhiteboard.Storage.Checks` for `win-x64` with `--self-contained true`. From the test desktop, run the following with that executable and a writable evidence directory on a different volume.

```powershell
powershell.exe -NoProfile -File .\scripts\Test-VolumeFailure.ps1 -VolumeRoot 'F:\' -ChecksExecutable '<published folder>\LocalWhiteboard.Storage.Checks.exe' -EvidenceDirectory "$env:TEMP\LocalWhiteboardVolumeEvidence"
```

The runner measures available space, drives the volume to Windows write failure, checks that a pending SQLite write is unacknowledged, and tests recovery export and retry. It also terminates a child process after an observed capacity failure and reopens the database to check which revision survived. Use a new disposable volume for each rerun.

Use both ZIP archives and their checksum files to test app replacement and data retention with `scripts/Test-Upgrade.ps1`. For a separate clean Windows guest without a network adapter, transfer the app ZIP and `scripts/Test-OfflineGuest.ps1` on local media. Run the guest test from its interactive Windows PowerShell 5.1 desktop.

```powershell
powershell.exe -NoProfile -MTA -File .\Test-OfflineGuest.ps1 -AppRoot 'D:\LocalWhiteboard.zip' -LogPath "$env:TEMP\LocalWhiteboard-offline.log" -VerifyPortableImport
```

Pass `-ExpectedDpi 192` to the offline smoke when checking a guest configured to 200% Windows scaling. This verifies the actual native DPI of the packaged window and compares its bounds with the monitor work area in device pixels.

Add `-VerifyPrintPreviewBounds` to verify the preview's native window and the full Print button fit inside the current monitor's work area. The check opens and closes print preview before continuing the offline editing workflow.

Use `-VerifyPrintScale` to check that print preview defaults to **Fit to printable area** and allows keyboard selection of **Actual size**.

Use `-VerifyLibraryLifecycle -ExpectedDpi 96` on a guest with 100% Windows scaling and at least a 1280 × 800 desktop. This extension uses the packaged controls to test page numbering and thumbnails, notebook search and covers, duplication, Trash and restore, manual backup restoration, and selected-region PNG export.

Use `-VerifyCanvas -ExpectedDpi 96` on the unlocked, disconnected `WhiteboardTester` guest to check full-width display, direct dragging, Undo and Redo, editing beyond the paper area, and identical canvas PNG output after reopening.

To verify protection of the last restorable backup, create a fixture below `%TEMP%` with `dotnet run --project tests/LocalWhiteboard.Storage.Checks -c Release -- --prepare-backup-guard-ui <fixture-folder>`. Transfer that folder to the offline guest and pass `-BackupGuardFixture <fixture-folder>` to `Test-OfflineGuest.ps1`. The script copies the fixture before testing. It confirms that the app refuses to delete the older usable snapshot, preserves both files byte for byte, and restores the older snapshot as a separate notebook with editable text.
