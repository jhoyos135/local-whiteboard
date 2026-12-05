# Local Whiteboard — research and implementation specification

Research date: October 26, 2026  
Status: Proposed specification; no application code or prototype has been created.  
Confirmed target: Windows PC/tablet with Surface Pen or an external drawing tablet.  
Working product name: Local Whiteboard.

## 1. Recommended direction

Build a Windows desktop notebook and whiteboard application using **C#, .NET 10 LTS, WPF, and SQLite**. Start with WPF's native ink facilities, then add a document model, notebook navigation, editable objects, reliable autosave, and portable backups. Make pen quality and recovery the first implementation milestone.

This recommendation is an engineering judgment based on the confirmed Windows target, not a measured performance result. WPF supplies a pen-specific rendering path: its DynamicRenderer can render stylus ink on a separate thread from the main interface. Microsoft also documents built-in selection, whole-stroke erasing, partial erasing, and inverted-pen handling. These are useful foundations, but they do not constitute a complete whiteboard editor. [WPF rendering](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/custom-rendering-ink), [editing modes](https://learn.microsoft.com/en-us/dotnet/api/system.windows.controls.inkcanvas.editingmode?view=windowsdesktop-10.0).

.NET 10 is currently an LTS release supported through November 14, 2028. Use the supported servicing release available when implementation starts, and recheck the support policy then. [Official .NET lifecycle](https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core).

The desired experience combines two ideas: Microsoft Whiteboard's freely arranged ink, images, text, and shapes, and Kindle Scribe's ordered notebook pages. Amazon documents adding, moving, deleting, and selecting notebook pages, which is the reference for page navigation. This project targets Windows hardware; Kindle Scribe is a workflow reference, not a deployment target. [Scribe page management](https://digprjsurvey.amazon.com/csad/help/node/Tq6OTco5USdWqZ91ZH).

## 2. Product context and scope

Microsoft confirms that its standalone Windows, iOS, and Android Whiteboard apps retired on October 16, 2026. Whiteboard remains accessible through Teams and the web for work or school accounts. The replacement should therefore remain useful without a Microsoft account, cloud service, or vendor subscription. [Microsoft retirement notice](https://support.microsoft.com/en-us/whiteboard/retirement-standalone-microsoft-whiteboard-apps).

“Same functionality” is interpreted here as a roadmap for the personal drawing and notebook experience. Full Microsoft 365 collaboration, enterprise administration, and cloud integrations are separate products in scope and effort. The feature matrix below makes the proposed release boundary reviewable; it does not claim complete Microsoft Whiteboard parity.

The core user journey is: open the app, create a notebook, write naturally, add a page or image, close the app, and reopen the same editable work later. Internet connectivity must have no effect on this journey.

### Proposed release scope

| Capability | First usable release | Expansion |
|---|---|---|
| Notebook library | Create, rename, duplicate, reopen, search titles, trash/restore | Folders, tags, richer search |
| Ordered pages | Add, duplicate, reorder, delete/restore; thumbnails and page numbers | Bulk actions; move pages between notebooks |
| Page backgrounds | Blank, ruled, grid, dots on unlimited canvases and A4/Letter paper in portrait or landscape | Custom templates and sizes |
| Pen and highlighter | Color, width, pressure, presets; adjustable smoothing | Textured pencil, tilt shading, additional brushes |
| Erasing | Whole stroke and partial stroke; configurable size | More sophisticated object-aware tools |
| Pen controls | Eraser end and barrel button where exposed by hardware | Per-device profiles |
| Selection | Direct click and drag, lasso and rectangle; move, scale, rotate, duplicate, delete; clipboard | Alignment, distribution, grouping |
| Images | Local PNG/JPEG, clipboard paste, drag/drop; resize, rotate, lock | Crop, additional formats, PDF backgrounds |
| Text | Editable text boxes; size, color, alignment | Rich text; offline handwriting recognition |
| Shapes | Line, arrow, rectangle, ellipse | Connectors, ruler, snap, optional ink-to-shape |
| Navigation | Pan, zoom, fit paper or canvas content, actual size; pen/touch separation | Continuous page scrolling; presentation mode |
| Undo/redo | All first-release document edits, including page actions | Persisted edit history across restarts |
| Storage | Local database, automatic saves, recovery, backups | Optional encrypted notebook format |
| Portability | Editable notebook snapshot; PNG export; Windows printing | Direct PDF export, SVG, documented interchange archive |
| Unlimited canvas | Default for new notebooks, fluid workspace without visible page edges; optional paper pages | Canvas regions and multi-sheet printing |
| Sticky notes/templates | Deferred | Notes, note grids, reusable templates |
| Collaboration | Deferred | Separate design for LAN or cloud collaboration |

Microsoft's ruler/shape enhancement and note-grid documentation provide concrete references for the expansion features. They should become explicit backlog items rather than an unspecified promise of parity. [Ruler and shapes](https://support.microsoft.com/en-us/whiteboard/use-ruler-and-enhance-shapes-in-whiteboard), [notes and grids](https://support.microsoft.com/en-us/whiteboard/add-notes-and-note-grids-in-whiteboard).

Excluded from the initial release: accounts, Teams integration, web embeds, online image search, AI, handwriting-to-text, audio recording, multi-user editing, mobile clients, and direct editing of Microsoft's proprietary notebook files. Existing PNG/JPEG exports can become background images, but importing a screenshot cannot recover editable original strokes. PDF import belongs to the expansion release.

## 3. Technology alternatives

| Option | Evidence and strengths | Tradeoffs and decision |
|---|---|---|
| **C# / WPF / SQLite** | Native Windows ink facilities and direct local file access | Recommended for this Windows-first product. Mixed-object editing, touch arbitration, large scenes, and persistence still require implementation. |
| **Tauri / React / Excalidraw / SQLite** | Excalidraw includes free drawing, shapes, images, undo, pan/zoom, and editable JSON; its source license is MIT | Best alternative if shared web UI becomes a priority. Requires notebook shell, database bridge, hardware validation, and deliberate offline packaging. |
| **Tauri / custom canvas / perfect-freehand** | Full control over stroke styling; perfect-freehand supports real pressure input | A stroke generator is only one component. Selection, erasing, transforms, export, accessibility, and document editing must be built. |
| **tldraw SDK** | A ready-made canvas/editor foundation | Production use requires an appropriate license; not the default for an independently usable local application. |
| **WinUI 3 / Win2D** | Native Windows alternative with custom rendering possibilities | Current Microsoft documentation lists InkCanvas/InkToolbar as experimental rather than stable. Recheck before choosing; do not assume UWP samples transfer unchanged. |
| **Use or extend Xournal++** | Existing handwriting application with pressure support, pages, images, layers, and PDF annotation | Fastest route to evaluating whether existing software already meets the need. A fork adopts its C++/GTK architecture and GPL licensing rather than providing a small reusable editor component. |

The Excalidraw package and its hosted application are distinct: the repository describes browser autosave and offline PWA behavior as hosted-app features. Embedding the editor alone does not deliver this project's storage requirements. [Excalidraw features](https://github.com/excalidraw/excalidraw/blob/master/README.md?plain=1), [MIT license](https://github.com/excalidraw/excalidraw/blob/master/LICENSE).

Tauri uses WebView2 on Windows. A web implementation would need to validate actual pressure and coalesced input on the packaged runtime; coalesced pointer events can improve sampling fidelity, but availability varies. perfect-freehand can consume real pressure when pressure simulation is disabled. These facts establish feasibility, not a latency guarantee. [Tauri runtime](https://v2.tauri.app/reference/webview-versions/), [pointer sampling](https://developer.mozilla.org/en-US/docs/Web/API/PointerEvent/getCoalescedEvents), [perfect-freehand](https://github.com/steveruizok/perfect-freehand).

tldraw documents offline client-side key validation, so licensing should not be confused with mandatory online validation. However, its licensing pages currently disagree about hobby-license telemetry. Resolve the exact package version and terms before adoption. [License terms](https://tldraw.dev/community/license), [license-key behavior](https://tldraw.dev/sdk-features/license-key).

The WinUI assessment is time-sensitive. [Microsoft's current control-gap list](https://learn.microsoft.com/en-us/windows/apps/windows-app-sdk/migrate-to-windows-app-sdk/what-is-supported).

Xournal++ should be a hands-on benchmark before development: write a page with the intended pen, insert images, manipulate strokes, and reopen a saved notebook. If that satisfies the whole need, adopting it may be more economical than building. The custom app remains justified for a tailored library, database/recovery workflow, and integrated notebook/board experience. [Xournal++ features](https://xournalpp.github.io/), [repository and license](https://github.com/xournalpp/xournalpp).

## 4. User interface and behavior

The library shows notebook titles, cover thumbnails, modification times, and a prominent New Notebook action. A notebook opens to its last page and viewport. Keep the library usable without generating every thumbnail first.

The editor has a collapsible page strip, central writing surface, compact tool palette, and visible save status. Offer a full-screen writing mode and left/right toolbar placement. Use at least 44 device-independent-pixel targets for frequent pen/touch actions as a product design target.

Paper pages have real boundaries and printable dimensions. Store coordinates in page units of 1/96 inch; map them through the viewport and monitor DPI. Changing zoom must not rewrite stroke coordinates. Proposed zoom range: 10–800%, with fit-page and fit-width shortcuts. Do not silently resize paper to fit additional writing.

An unlimited canvas fills the editor and pans in every direction within the supported document coordinate range. Fit content centers the editable objects. Existing notebooks open in their saved layouts. Page setup switches between canvas and paper while preserving every object's coordinates. When objects extend beyond a selected sheet, confirm the change and keep the full editable drawing available in canvas mode.

With the mouse, drag an image, text box, or shape directly while Pen is selected. The Select tool also picks ink, makes selection handles available, and allows dragging editable objects. Double-click text to edit it. Keep stylus inking and activation of locked objects consistent with the selected tool and the document's lock rules.

Keyboard defaults: Ctrl+Z undo, Ctrl+Y/Ctrl+Shift+Z redo, Ctrl+S flush saves, Ctrl+C/X/V clipboard, Delete remove selection, Escape cancel selection/tool operation, and Space+drag pan. Text editing receives its own shortcuts first. Menus expose the same actions with accessible names and keyboard focus.

Each notebook owns an undo stack for the current session. Each completed stroke is one action; one eraser gesture is one action even when it splits multiple strokes. Undoing an action on another page navigates to the affected page. Undo/redo operations are themselves saved. Restart restores content but does not promise restoration of the session's undo stack.

## 5. Pen input and rendering requirements

Smooth handwriting is a release gate, not a visual polish task.

1. Pen contact draws; hovering never draws. Preserve pressure samples where the device provides them. Mouse drawing uses a stable width unless the user enables a simulated-pressure brush.
2. Pen mode is the default on pen-capable devices. Finger contact navigates only when no pen is actively writing. Suppress touch gestures during pen contact and, when reported, pen proximity; use a short tested grace period afterward. Provide a touch-navigation off switch for troublesome hardware.
3. Finger drawing is an explicit mode. A mouse remains fully functional for tools, drawing, selection, and navigation.
4. Handle stylus capture loss, leaving the window, task switching, sleep, and device removal. Preserve valid partial ink and end the operation cleanly; never connect unrelated gestures with a stray line.
5. Ignore duplicate mouse events promoted from an already-handled stylus gesture. Test barrel buttons and eraser-end behavior per device rather than assuming uniform driver mappings.
6. Retain raw points and pressure. Apply modest smoothing; preserve small handwriting, dots, corners, and deliberate pauses. Store the brush/rendering version and parameters so saved ink does not change appearance after an update.
7. Freeze the camera transform during an active stroke. A touch gesture must not move the coordinate system underneath the pen.

WPF exposes digitizer data through StylusPoint/plug-in facilities, including coordinates and pressure; additional capabilities depend on the hardware. The application must record which optional fields are present. [Microsoft stylus input documentation](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/intercepting-input-from-the-stylus).

### Rendering design

Use separate responsibilities for live ink, committed content, backgrounds, and selection handles. Start the feasibility spike with InkCanvas. Before expanding the UI, prove that its dynamic ink can hand off into the proposed mixed-object scene without jumping, flickering, or changing thickness.

The canonical scene contains ink, images, text, and shapes in one explicit stacking order. Do not rely on one InkCanvas automatically providing arbitrary interleaving of strokes and child controls. If its layout/stacking model blocks the requirement, use a custom WPF ink surface with DynamicRenderer and a committed DrawingVisual scene. That is a bounded architecture decision for the initial spike.

Use one coordinate transform for rendering, hit testing, erasing, clipboard placement, and export. Keep image decoding, database writes, backups, thumbnails, and export work off the live input path. Pass immutable data to background workers; do not share mutable WPF objects across threads.

Load the current page and a small neighbor cache. Virtualize page thumbnails. Use viewport culling and a spatial index as needed; avoid one heavyweight control per sampled point. Treat highlighter compositing, image transparency, partial erasing, and transformed stroke widths as golden-image test cases.

## 6. Architecture and dependencies

| Component | Responsibility |
|---|---|
| WPF desktop shell | Windows, library, page strip, tools, keyboard/accessibility, file dialogs |
| Input adapter | Stylus/mouse/touch classification, sampling, capture, device capability reporting |
| Ink and scene renderer | Live ink, committed objects, viewport, hit testing, selection overlay |
| Document core | Typed elements, geometry, page order, commands, undo/redo; no WPF UI dependencies |
| Persistence service | Single ordered writer, transactions, save acknowledgments, recovery, migrations |
| Asset/export service | Image decoding, embedded assets, snapshots, thumbnails, PNG and printing |

Keep the document model independent of the rendering toolkit to make a later client possible. This reduces data-format coupling; it does not make the WPF UI portable.

Proposed initial dependencies: WPF/.NET desktop runtime, Microsoft.Data.Sqlite with its native SQLite dependency, built-in image/printing facilities, and a small MVVM helper only if it saves meaningful boilerplate. Use direct, explicit database operations for the first schema rather than a large application framework. Pin versions and record transitive licenses when implementation begins.

Direct PDF generation is an optional later dependency. Do not assume current PDFsharp releases are MIT: its current license page states that version 6.5.0 onward uses AGPL/commercial dual licensing, while an older FAQ still says MIT. Resolve exact-version licensing and maintenance before selecting an export package. Initial printing can use Windows' Print to PDF when that printer is installed. [Current PDFsharp license](https://docs.pdfsharp.net/General/License/License.html).

## 7. Local data and editable format

Use **one SQLite database per notebook**, plus a small rebuildable library catalog. Each notebook is self-contained, including its images. This keeps notebook portability and recovery independent of other notebooks.

Default active data location: `%LOCALAPPDATA%\LocalWhiteboard\`. Store managed notebooks under `Notebooks\<id>\notebook.db`, backups under `Backups\`, and disposable thumbnails under `Cache\`. The existing source workspace is inside OneDrive; the running application's databases should not be stored there by default.

Use a single application instance/writer for a given notebook. WAL databases rely on same-host shared state and may include companion files; this is not a multi-computer synchronization format. Keep live databases on a local disk. Only completed, closed export/backup snapshots may be copied to OneDrive or a network share. [SQLite WAL constraints](https://sqlite.org/wal.html).

### Proposed logical records

| Record | Essential content |
|---|---|
| Notebook metadata | Stable ID, title, schema/app-format versions, timestamps, latest committed revision |
| Page | Stable ID, order, title, paper/board kind, dimensions, background settings |
| Element | Stable ID, page ID, type, z-order, transform, bounds, locked state, payload version |
| Stroke payload | Point coordinates, normalized pressure, available timestamps/tilt, brush settings and version |
| Image payload | Asset hash, crop/transform metadata, opacity |
| Text/shape payload | Editable text/style or geometry; text font references and fallback information |
| Asset | Content hash, MIME type, dimensions, original embedded bytes |
| Pending stroke | Stroke ID, page ID, incremental point chunks, style, recovery state |
| Deleted item | Recoverable page/element/notebook metadata with deletion time |
| Migration record | Applied schema versions and migration timestamps |

Use normalized rows for identity, ordering, and lookup; versioned structured payloads for object details; compressed point blocks where justified by measurement. Avoid one SQL row per sampled point. Preserve editable stroke data; a page bitmap is only a cache/export. WPF's ink serialization may be an optional cache, but must not be the only authoritative representation.

Enable foreign keys and enforce page/element ownership. Store new assets and their referencing elements in the same transaction. Deduplicate images by content hash. Garbage-collect unused assets only after considering recoverable deleted content; backups retain their own copies. The library catalog can be reconstructed by reading notebook metadata.

## 8. Autosave, durability, and recovery

Proposed operational policy:

| Event | Required behavior |
|---|---|
| Pen down/movement | Render immediately; accumulate samples without waiting for disk |
| Pen up | Enqueue a complete stroke command immediately |
| Long stroke | Enqueue incremental recovery chunks approximately every 250 ms |
| Object/text/page edit | Enqueue a command; batch rapid text edits up to 250 ms |
| Continuous editing | Do not postpone writes indefinitely waiting for an idle period |
| Ctrl+S, page switch, close | Request a flush through a specific revision; close waits or shows an explicit save failure |
| Successful commit | Acknowledge the committed revision; update save status only if all visible edits are included |
| Write failure | Retain pending edits, show “Not saved,” allow retry and a recovery export; never silently discard |

Use one dedicated database worker with ordered commands and short transactions. Microsoft.Data.Sqlite's async methods execute synchronously, so simply adding `await` on the UI thread is insufficient. [Provider limitations](https://learn.microsoft.com/en-us/dotnet/standard/data/sqlite/async).

Configure WAL and `synchronous=FULL` as the starting durability policy. FULL in WAL mode adds a commit sync; NORMAL may lose recently committed transactions after power loss. Benchmark the overhead on the target SSD rather than weakening durability by default. Hardware and filesystem failures remain outside an absolute no-loss guarantee. [SQLite durability modes](https://sqlite.org/pragma.html#pragma_synchronous).

Update current notebook state and revision in the same transaction. Finalizing a stroke inserts its final element and removes its pending chunks atomically. Stable stroke IDs prevent duplicate recovery. The app does not need a permanent event-sourcing log for the first version.

Save states: **Saving**, **Saved locally**, and **Not saved — action needed**. “Saved locally” means all current edits have received a successful database commit acknowledgment, including completion of any active stroke. A completed earlier revision must not cause newer pending edits to appear saved.

On abnormal restart, recover committed content and offer recovered partial strokes separately. Preserve damaged files before recovery attempts. Never replace a corrupt notebook with an empty one. Offer a verified backup, a recoverable copy, and an intelligible error report.

Initial target: completed changes become committed within one second on the reference hardware under normal load. This is a performance target, not a guarantee during disk-full, permission, or hardware failures. In such cases the interface must remain truthful about pending data. Use a bounded queue; if persistence cannot keep up, stop accepting additional edits before exhausting memory and explain the save problem.

### Backup and portable notebook behavior

Create consistent snapshots with SQLite's online backup mechanism, not by copying only an open `.db` file. Write to a temporary destination, complete and validate it, close it, then publish the final filename. [SQLite backup API](https://sqlite.org/backup.html).

Proposed retention: hourly snapshots while changed for the last 24 hours, plus 7 daily snapshots, with a visible storage cap and manual cleanup. Create a verified pre-migration backup independently of the routine quota. Keep at least the latest known-good backup where storage permits; surface inability to make a backup.

“Export editable notebook” produces a standalone SQLite snapshot with a proposed `.lwb` extension, schema version, and all assets embedded. “Open/Import notebook” validates it and creates a managed local copy with a new notebook identity. Clearly show that subsequent autosaves update the library copy; the exported file is a snapshot. Future direct-file editing would require a separate locking and conflict design.

Backup restore first creates a separate recovered notebook so users can inspect it. Do not overwrite the original silently. A backup on the same drive protects against editing errors, but not loss of that drive; offer an optional user-chosen destination for completed snapshots.

## 9. Import, export, and boundaries

First release accepts local PNG/JPEG files and clipboard bitmaps. Embed originals so moving the source image does not break a notebook. Decode reduced-resolution previews for display while retaining source resolution for export. Proposed initial limits are 50 MB compressed and 100 megapixels per imported image; oversized items require explicit downsampling. Validate dimensions before allocating large buffers.

PNG export supports the paper page, the visible canvas area, or the selected region with a documented resolution and a white or transparent background. Printing previews the paper page or the visible canvas area at physical sheet dimensions. Editable notebook export preserves the complete canvas and its viewport.

Later PDF import stores the original document, renders selected pages as locked backgrounds, and keeps new ink separately editable. It does not promise PDF text editing. Direct PDF export should preserve vector ink/shapes where feasible and use documented raster fallbacks for unsupported effects. Text/font fallback and highlighter transparency need comparison tests.

Use typed document deserialization with bounds, count, and schema validation. Imported notebooks are data: do not execute scripts, resolve arbitrary object types, or load executable XAML from them. Unsupported future versions open read-only or produce a clear compatibility message; never silently downgrade them.

All core assets, templates, fonts needed for the shipped interface, and runtime dependencies must be available locally. No required telemetry, license server, CDN, local web server, or cloud account. Store diagnostic logs locally without notebook text or images by default. Encryption at rest is not part of version one and must not be implied by “local.”

## 10. Acceptance criteria

The figures below are proposed engineering targets, not claims about a tested implementation. Establish a named reference Surface-class device and one external drawing tablet before building. Record OS, driver, display refresh rate, CPU, RAM, and storage.

| Area | Release test |
|---|---|
| Real handwriting | Ten minutes of small cursive writing, diagrams, quick strokes, dots, and pressure variation; no missing strokes, duplicate strokes, unintended joins, or visible pen-up shape changes |
| Latency | Target p95 input-arrival-to-render-submission under 16 ms; separately measure physical pen-to-visible-ink with high-speed video, targeting p95 at or below 50 ms on the reference device |
| Frame pacing | Target 60 fps interaction on a 60 Hz display, with p95 frames within 16.7 ms on the reference workload; report tail stalls separately |
| Palm/touch | Rest palm during writing without stray ink or page movement; two-finger navigation works after pen release; test left- and right-handed use |
| Coordinates | No alignment drift at 100%, 150%, and 200% Windows scaling, across monitor changes and 10–800% zoom |
| Unlimited canvas and direct manipulation | Move text, images and shapes with a mouse drag, and select ink with the Select tool. Draw beyond the former sheet in each direction, pan and zoom, reopen the editable content and last viewport, and verify visible-area PNG and print clipping. Convert existing paper to canvas and back, undo the conversion, and confirm that the full original geometry remains editable. |
| Save/reopen | Pressure, transforms, stacking, assets, text, backgrounds, and page order round-trip without editable data loss |
| Crash recovery | Repeatedly terminate during drawing, stroke finalization, imports, duplication, saving, and backup; reopen all acknowledged revisions and recover complete pending chunks without duplicates |
| Failure handling | Disk full, read-only destination, unavailable backup drive, and failed migration never show a false “Saved” state or overwrite the last good file |
| Undo | Stroke splitting, mixed-object transforms, page deletion, and paste are reversible as complete operations |
| Offline installation | Install from a complete local package on a clean supported Windows machine; create, edit, export, close, and reopen with networking disabled |
| Portability | Export notebook, move it to another offline installation, import, and continue editing with all images intact |
| Accessibility | Keyboard-operable shell/tools, visible focus, labeled controls, high contrast, and clear save errors |

Reference workload: 100 pages; typical page with 2,000 strokes averaging 100 points, 10 decoded images sized around 2 MP, and 100 other objects. Stress workload: 10,000 strokes/one million points on one page. Test the typical workload against the targets; use stress results to define practical limits and optimization work. A 100-page notebook must not load every page's full-resolution content into memory.

Startup target: usable library within 2 seconds and a typical cached page within 500 ms on the reference SSD. These targets must be revised explicitly if the initial prototype disproves them. Automated mouse replay cannot replace real pen and palm testing.

## 11. Implementation phases and gates

| Phase | Deliverable | Gate |
|---|---|---|
| 0 — Feasibility, approximately 1–2 weeks | Compare Xournal++; minimal native ink experiment; pressure/touch tests; mixed-object rendering and autosave stress experiment | Pen behavior and live-to-committed rendering pass on actual hardware; choose InkCanvas adaptation or custom surface |
| 1 — Durable notebook core, approximately 2–3 weeks | Library, ordered pages, paper styles, pen/highlighter/eraser, versioned data, autosave, recovery, backups | Offline notebook survives repeated interruption and reopens correctly |
| 2 — Editable whiteboard content, approximately 2–4 weeks | Images, text, basic shapes, lasso, transforms, clipboard, undo/redo, PNG/printing, editable snapshots | Full core user journey and round-trip tests pass |
| 3 — Release hardening, approximately 2–3 weeks | Large-document tuning, migration tests, accessibility, installation, device matrix | Acceptance suite passes; documented limitations and recovery procedure |
| 4 — Expansion, separately estimated | PDF annotation/export, sticky notes, ruler, templates, richer organization | Prioritize using real usage and separate acceptance criteria |

Planning envelope for a polished first release: roughly **7–12 engineering weeks for one experienced Windows developer**, assuming access to the target hardware and no major ink-stack blocker. This is an initial estimate, not a delivery commitment. Measure and re-estimate after Phase 0. Full Microsoft Whiteboard parity and multi-platform support are outside that envelope.

Ship self-contained Windows builds so users do not install a development SDK or database server. Start with the architecture used by the target device; plan separate x64 and ARM64 packages and verify native SQLite dependencies for each supported architecture. Test installation, upgrade, and uninstall; upgrades and uninstall must preserve notebooks unless the user explicitly chooses data removal. Packaging/signing choice can be finalized during release hardening.

## 12. Decisions recorded and questions for implementation

Confirmed: Windows first; Surface Pen or drawing tablet; drawing/writing, multiple pages, images, local operation, automatic persistence, and reopening editable work.

Proposed defaults: native WPF implementation; .NET 10 LTS; page-first notebook interface; one SQLite database per notebook; managed local library; independent editable snapshots; no network dependency; vector/editable strokes as the source of truth.

Before Phase 0, record the exact PC/tablet, Windows version, pen model, tablet driver, and whether Windows Ink input is enabled. Unlimited canvas and direct object manipulation are in the first usable release. PDF annotation remains an expansion feature.

Recheck framework support, WinUI ink availability, SQLite/native dependency patches, and package licenses at implementation time. The proposed design deliberately leaves performance claims subject to measurement and keeps dependency decisions separate from the user's ownership of their notebooks.
