using System.Runtime.InteropServices;
using Microsoft.Data.Sqlite;

// Installed only in the disposable duplication child, after its first copy is published.
internal static class DuplicateCrashProbe
{
    private const string SqliteLibrary = "e_sqlite3";

    internal static void PauseAtStagingConnection(string notebookDirectory, Action duplicate, Action<string> pause)
    {
        var scope = Path.GetFullPath(notebookDirectory);
        Exception? callbackError = null;
        AutoExtension callback = (connection, _, _) =>
        {
            try
            {
                var filename = Marshal.PtrToStringUTF8(DbFilename(connection, "main"));
                if (filename is null || Path.GetDirectoryName(filename) is not { } staging)
                    return SQLitePCL.raw.SQLITE_OK;
                var name = Path.GetFileName(filename);
                if (string.Equals(Path.GetDirectoryName(staging), scope, StringComparison.OrdinalIgnoreCase) &&
                    Path.GetFileName(staging).StartsWith(".staging-", StringComparison.Ordinal) &&
                    name.StartsWith(".lwb-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal))
                    pause(filename);
                return SQLitePCL.raw.SQLITE_OK;
            }
            catch (Exception error)
            {
                callbackError = error;
                return SQLitePCL.raw.SQLITE_ERROR;
            }
        };
        var entry = Marshal.GetFunctionPointerForDelegate(callback);
        if (Register(entry) != SQLitePCL.raw.SQLITE_OK)
            throw new InvalidOperationException("SQLite did not register the duplication checkpoint.");
        try { duplicate(); }
        catch (SqliteException) when (callbackError is not null)
        {
            throw new InvalidOperationException("The duplication checkpoint could not signal its staging file.", callbackError);
        }
        finally
        {
            _ = Cancel(entry);
            GC.KeepAlive(callback);
        }
        throw new InvalidOperationException("Duplication finished without reaching the staged SQLite connection checkpoint.");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int AutoExtension(IntPtr connection, IntPtr error, IntPtr api);

    [DllImport(SqliteLibrary, EntryPoint = "sqlite3_auto_extension", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Register(IntPtr entry);

    [DllImport(SqliteLibrary, EntryPoint = "sqlite3_cancel_auto_extension", CallingConvention = CallingConvention.Cdecl)]
    private static extern int Cancel(IntPtr entry);

    [DllImport(SqliteLibrary, EntryPoint = "sqlite3_db_filename", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr DbFilename(IntPtr connection, [MarshalAs(UnmanagedType.LPUTF8Str)] string dbName);
}
