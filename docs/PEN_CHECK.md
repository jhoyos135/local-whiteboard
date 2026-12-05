# Local Whiteboard hardware pen check

This optional kit runs the release's editor and SQLite writer with a reference notebook in a new temporary library. It includes the Windows x64 runtime and works offline. Run the normal application from its separate release ZIP.

## Record timing and handwriting

1. Extract the whole pen-check ZIP. Keep the `App` and `Fixture` folders together. Run **App\LocalWhiteboard.PenCheck.exe**.
2. Use the reference notebook's first page. Leave **Pen** selected and **Smoothing** at its default 20% while recording. Write naturally for several minutes with an actual pen. Include fast and slow strokes, small handwriting, dots, and light-to-heavy pressure. Keep writing within the paper.
3. Complete the physical handwriting and touch checks in the release acceptance checklist. Test both hands and exercise the device's hover, pressure, barrel button, and eraser end where supported. Test zero and higher smoothing during the visual checks.
4. Close the editor normally after it displays **Saved locally**. The kit shows the location of `pen-timing.json` and the test notebook. Choose **File > Export editable notebook** before closing if you need a separate portable copy.
5. Record the device and pen models, Windows build, tablet driver and Windows Ink setting, display resolution and refresh rate, Windows scaling, and the capability text under **Help > Keyboard and tools**. Record timing and the visual results for each physical setup separately.

## Read the timing report

- `PointerToSubmit` uses Windows pointer timestamps, including available coalesced samples. `WindowToSubmit` starts when the editor window begins processing the pointer message. Both end at the WPF compositor channel commit. `FirstContact` reports the first contact in each matched stroke.
- Check stroke and sample counts along with `UnmatchedMessages`, `PendingMessages`, `MissingTimestamps`, `UnavailableHistory`, `OmittedHistorySamples`, and `DroppedAfterLimit` before interpreting p95. A report with no matched samples has no latency result. The recorder includes only default-smoothing pen ink. Mouse and touch gestures and other smoothing values still work in the editor.
- The report includes the editor, WPF, and fixture hashes for comparison with `kit-manifest.json`. Timing files contain elapsed times, counters, capabilities, and file hashes. The separate temporary notebook contains the test handwriting.
- Measure contact-to-visible-ink separately with a camera at 240 fps or higher. Capture the tip and display together. Count frames for at least 50 randomized contacts and convert each interval to milliseconds using the recorded video rate. Keep the original footage and compare its p95 with the 50 ms target. The timing JSON ends at software submission.

The release acceptance checklist also covers physical mixed-DPI displays, frame pacing, and printing. [Acceptance checklist](ACCEPTANCE.md)
