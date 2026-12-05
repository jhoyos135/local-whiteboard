# Local Whiteboard user guide

Open **Local Whiteboard**, select **New notebook**, and enter a title. Its first page is a white canvas that fills the editor. Draw with a pen or mouse, and wait for **Saved locally** before copying or moving work. When you reopen the notebook from the library, the app restores the last page and its zoom and position.

## Notebooks, canvases, and paper

- Use **Library** to return to your notebooks. Search by title, or select a notebook and use **Notebook actions** to rename, duplicate, or move it to Trash. Use **Trash**, select a notebook, and choose **Restore notebook** to bring it back.
- Use **+ Page** to add an unlimited canvas or a Letter or A4 sheet. Each can use a blank, ruled, grid, or dotted background. The page strip shows previews and page numbers. The **Notebook** menu and the page’s **Actions** menu provide rename, duplicate, move up or down, page setup, and Trash.
- Open **Notebook > Page setup** and select **Unlimited canvas** to remove a paper page’s visible edges. Changes keep editable objects at their original coordinates. Switch to canvas again to see objects outside a sheet. Use **Notebook > Restore pages** to recover a deleted page.

## Write and navigate

- **Pen** uses pressure when the device reports it. **Marker** draws a translucent highlighter. Choose a color, adjust its width and smoothing, or select a brush preset. **Erase** removes parts of ink strokes. **Stroke** removes entire strokes. The **Eraser size** slider controls the area each gesture reaches.
- On a compatible device, the inverted pen uses the whole-stroke eraser and the recognized barrel button uses the partial eraser. Driver mappings vary. After using a pen, open **Help > Keyboard and tools** to see which capabilities Windows reported.
- Touch navigates by default when the pen is clear of the display. Drag to pan and pinch with two fingers to zoom. Turn off **Touch navigation** if accidental movement persists. Turn on **Finger drawing** when you want touch to use the selected tool.
- Use **Pan**, hold **Space** while dragging on the drawing surface, or drag with the middle mouse button. Use the zoom buttons or wheel to zoom from 10% to 800%. **Fit content** centers the objects on a canvas. On paper, use **Fit page**. **Pages** hides the page strip, **View > Switch toolbar side** moves the tools, and **F11** enters or leaves full-screen writing.

## Add and edit objects

- Choose **Insert > Image** or drop a local PNG or JPEG onto the page. Paste a clipboard bitmap with **Ctrl+V**. The image is embedded, so you can move the source file without breaking the notebook. Prepare a smaller image in another app if the original exceeds 50 MiB or 100 megapixels.
- Choose **Insert > Text box**, or select **Text** and click where it should appear. Edit the words, size, color, and alignment in the text dialog. Double-click an existing box to edit it, or select it and choose **Edit > Edit selected text**.
- Choose a shape tool and drag on the page, or use **Insert > Shape** from the keyboard. Line, Arrow, Box, and Ellipse stay editable.
- Click and drag a text box, image, or shape with the mouse while **Pen** is selected. Choose **Select** or press **V** on the canvas to pick any object, including ink. Use **Lasso** or **Area** to enclose several objects. Drag the selection to move it, use its resize and rotation handles, or choose **Edit > Transform selection** to enter exact values. **Edit > Toggle lock** protects an item from transforms, cutting, deleting, and erasing until it is unlocked.
- Copy, cut, paste, and duplicate using the **Edit** menu. Pasting objects keeps their editable content. Undo and redo apply to document edits in the current notebook session, including changes on another page. Undo history starts fresh when the app restarts.

| Shortcut | Action |
|---|---|
| `Tab` / `Shift+Tab` | Move focus between controls |
| `Alt` | Activate menu access keys |
| `Ctrl+Z` | Undo |
| `Ctrl+Y` / `Ctrl+Shift+Z` | Redo |
| `Ctrl+S` | Save now |
| `Ctrl+C` / `Ctrl+X` / `Ctrl+V` | Copy, cut, or paste |
| `Ctrl+D` / `Delete` | Duplicate or delete the selection |
| `Ctrl+Left` / `Ctrl+Right` | Select the previous or next object while the drawing surface has focus |
| Arrow keys / `Shift` + arrow keys | Move selected objects by a small / large step |
| `Escape` | Cancel a gesture or clear selection |
| `V` | Select objects while the drawing surface has focus |
| `Ctrl+0` | Fit paper or canvas content |
| `Ctrl+Shift+0` | Fit width |
| `Ctrl+1` | Actual size |
| `Ctrl++` / `Ctrl+-` | Zoom in or out |
| `Ctrl+P` | Open print preview |
| `F11` | Toggle full-screen writing |

## Export and print

- **File > Export editable notebook** creates an `.lwb` snapshot with every page and its embedded images. Copy that file to another Windows PC. Use **File > Import editable notebook** to validate it and create a new library copy. Later changes autosave to that library copy. Export again to make an updated snapshot.
- **File > Export PNG** renders the paper page, the visible canvas area, or the current selection region. Use **Fit within 4,096 pixels** or choose a fixed DPI for a canvas export. Choose a white or transparent background. Pan and zoom to frame the export area, or use **Fit content** to frame your objects.
- **File > Print preview** shows the paper page or the visible canvas area before opening the Windows print dialog. **Fit to printable area** scales the visible region down when the selected paper or margins require it. **Actual size** keeps the original dimensions and clips content beyond the printable area. Use **Microsoft Print to PDF** to create a PDF when that Windows printer is installed.

## Save, backup, and recover

- **Saving** means an active stroke or recently completed edits have yet to be acknowledged by SQLite. **Saved locally** means the app has received that acknowledgment. **Not saved — action needed** means some edits are pending. Keep the app open, free space or fix permissions, and choose **Retry save**. If the problem persists, choose **Save recovery copy** and pick a writable location with sufficient free space. Verify the recovered copy before relying on it.
- **File > Backups and recovery** lists notebook snapshots and offers a manual backup. Use a different physical drive for protection against disk failure. Automatic backups keep changed hourly snapshots for the last 24 hours and up to seven daily snapshots. The routine backup target is 2 GiB across the library. Manual and pre-upgrade database snapshots are separate from that rotation.
- Restore a snapshot into a separate recovered notebook. Check the pages, images, and recent handwriting before using it as your working copy. The damaged original stays available for diagnosis. If the app offers partial strokes after a crash, review and accept the recovery before continuing.
- **Help > Open data folder** opens your local library. The default folder is `%LOCALAPPDATA%\LocalWhiteboard`. It contains `Notebooks\<id>\notebook.db`, `Backups`, and a disposable `Cache`. Keep active notebooks on your local disk. To share or sync work, copy a completed `.lwb` export or backup. Copying only an open `notebook.db` can omit changes still in its SQLite write-ahead log.

Notebook files and backup snapshots are stored unencrypted. Windows file permissions and device encryption determine who can read them on disk. An offline installation needs the Windows printer or tablet drivers you intend to use.
