# Known limitations

- This unsigned Windows x64 build is a preview. Physical Surface Pen, external tablet, palm rejection, high-speed pen latency, and monitor-DPI acceptance require hands-on verification. See the [verification results](VERIFICATION.md) and [acceptance procedures](ACCEPTANCE.md).
- A first launch can take longer while endpoint security inspects a new executable. Norton AutoSandbox added about 26 seconds before the interactive app launched on the test host.
- The largest pages may take longer to open and render. Page and image limits bound memory use. Editable notebook snapshots preserve original accepted image bytes, while the on-screen view and raster/print rendering use resolution-bounded decodes.
- A notebook can hold up to 10,000 pages including pages in Trash. Page actions that need another page record report the limit before changing the notebook.
- Image insertion accepts PNG and JPEG or a clipboard bitmap. For inputs over 50 MiB or 100 megapixels, resize a separate copy in an image editor and insert that copy. PNG export offers 96, 150, or 300 DPI. If the images needed for one export exceed its 512 MiB working limit, choose a smaller region or a lower resolution. Printed images are sampled at up to 300 DPI. Ink, shapes, and text retain vector geometry in the print document.
- Canvas PNG exports and printing use an explicit area. **Fit content** frames the drawing within the supported zoom range. Very widely spaced objects may require separate captures. The editable notebook retains the full canvas. Available sheet sizes and margins depend on the selected Windows printer. Microsoft Print to PDF can be selected if installed.
- Undo and redo history is stored in memory for each notebook during the app session. It starts fresh after the app restarts. Notebook Trash and the notebook's page Trash persist across sessions.
- Live notebook files belong on a local drive. Store only closed editable snapshots on network shares or in cloud sync folders.
- SQLite on Windows can reject deeply nested paths. If an editable export or import reports that SQLite cannot open the file, use a shorter local path.
- Collaboration, mobile clients, AI, handwriting recognition, and PDF annotation are deferred.
