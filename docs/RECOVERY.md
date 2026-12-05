# Backups and recovery

The active library is in `%LOCALAPPDATA%\LocalWhiteboard\Notebooks`. Each notebook uses a separate SQLite database with embedded images. Choose **Help → Open data folder** to find it. Active databases can have companion journal files, so use the app's snapshot actions for any copies you want to move or sync.

## Make and restore backups

- **File → Backups and recovery** creates or displays managed backups for the current notebook. Automatic snapshots are checked while the notebook is open. Retention keeps up to 24 hours of changed hourly snapshots and seven daily snapshots, subject to a 2 GiB library-wide soft cap and a provision to keep the latest known-good copy where possible.
- **Save a backup to another location** writes a completed `.lwb` file to a folder you choose. Keep a separate copy on another physical drive if you want protection against drive loss. Manual and pre-migration backups have separate retention.
- **Restore selected snapshot as a new notebook** creates a recovered library copy you can inspect alongside the original. Use **Restore an external backup file** for a snapshot stored elsewhere. You can also use **Import notebook** on portable `.lwb` copies.
- The backups dialog shows managed snapshots newest first, with a list number, local timestamp, type, and size. Check the snapshot shown in the confirmation dialog before removing it. The app protects the newest snapshot that passes its recovery checks, even when a more recent snapshot is damaged.

Manual and automatic backups and editable exports validate page contents and images before publishing the copy. If the latest automatic snapshot is damaged, the app can create a replacement in the same hour. Restoring any snapshot validates its page contents and images before publishing the recovered notebook.

If a snapshot destination is unavailable, reconnect its drive or choose another folder and retry. For a read-only or access-denied destination, choose a writable folder. If the destination is full, free space there or use another drive. A failed snapshot keeps the previous completed copy intact.

## Interrupted or failed saves

**Saved locally** means SQLite acknowledged the visible changes. **Saving…** means a gesture, newer revision, or viewport change is still pending. If you see **Not saved — action needed**, leave the app open, address the problem shown in the status tooltip, and choose **Retry save**. Use **Save recovery copy** if you cannot write to the original location. Import the resulting `.lwb` and inspect the recovered content before depending on it. The app may ask for explicit confirmation before abandoning writes to the original notebook after a recovery copy succeeds.

At startup after an interruption, the app can offer unfinished ink captured up to the last committed recovery checkpoint. You can restore it to its original pages, discard it, or defer the decision. The last fraction of a gesture can be lost if it had yet to reach a durable checkpoint.

If a recovery record is damaged, the notebook still opens to its saved page. The app preserves a diagnostic copy in `%LOCALAPPDATA%\LocalWhiteboard\Recovery` before restoring the readable beginning of an interrupted stroke. Accepting recovery adds editable ink and clears the checkpoints for the accepted strokes in the same save. Unreadable records remain available for diagnosis. Choosing to discard removes only unfinished strokes with intact records. Use **Preserve damaged database files** in the recovery dialog if you need another diagnostic copy.

A recovery copy combines pending edits with the readable managed database. If the database or drive is unreadable, use the latest readable backup, preferably one kept on another drive.

If a notebook is marked **Needs recovery**, open its recovery dialog and choose **Preserve damaged database files**. Keep that diagnostic folder intact. It includes the original database and available companion files. Restore a verified snapshot as a separate notebook. The original database stays in the library.

Notebook contents and backups are stored without app-level encryption. The diagnostics log keeps exception types and codes and omits notebook content.
