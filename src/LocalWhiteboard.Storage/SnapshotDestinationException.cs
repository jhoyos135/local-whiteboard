using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalWhiteboard.Storage;

public enum SnapshotDestinationFailure { Unavailable, AccessDenied, OutOfSpace, WriteFailed }

public sealed class SnapshotDestinationException : IOException
{
    public string Destination { get; }
    public SnapshotDestinationFailure Reason { get; }

    internal SnapshotDestinationException(string destination, SnapshotDestinationFailure reason, Exception cause)
        : base($"{Instructions(reason)}{Environment.NewLine}{destination}", cause)
    {
        Destination = destination;
        Reason = reason;
    }

    internal static bool IsFileFailure(Exception error) => error is IOException or UnauthorizedAccessException;

    internal static bool IsDatabaseIoFailure(SqliteException error) =>
        error.SqliteErrorCode is raw.SQLITE_CANTOPEN or raw.SQLITE_IOERR or raw.SQLITE_READONLY or raw.SQLITE_FULL;

    internal static SnapshotDestinationException FromFileFailure(string destination, Exception cause) =>
        new(destination, FileFailureReason(cause), cause);

    internal static SnapshotDestinationException FromDatabaseFailure(string destination, string stagingPath, SqliteException cause) =>
        Probe(destination, stagingPath, cause) ?? new SnapshotDestinationException(destination, cause.SqliteErrorCode switch
        {
            raw.SQLITE_FULL => SnapshotDestinationFailure.OutOfSpace,
            raw.SQLITE_READONLY => SnapshotDestinationFailure.AccessDenied,
            _ => SnapshotDestinationFailure.WriteFailed
        }, cause);

    // The SQLite online backup API can report I/O from either file. Require separate evidence before blaming the destination.
    internal static SnapshotDestinationException? Probe(string destination, string stagingPath, SqliteException cause)
    {
        try
        {
            using var check = File.OpenHandle(stagingPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            // SQLite can need a new journal even when its staged database remains writable.
            using var journalCheck = File.OpenHandle(stagingPath + ".probe", FileMode.CreateNew, FileAccess.Write,
                FileShare.None, FileOptions.DeleteOnClose);
        }
        catch (Exception fileError) when (IsFileFailure(fileError))
        {
            var reason = FileFailureReason(fileError);
            if (reason != SnapshotDestinationFailure.WriteFailed)
                return new SnapshotDestinationException(destination, reason, new AggregateException(cause, fileError));
        }
        return null;
    }

    private static SnapshotDestinationFailure FileFailureReason(Exception cause)
    {
        if (cause is UnauthorizedAccessException) return SnapshotDestinationFailure.AccessDenied;
        if (cause is DirectoryNotFoundException or DriveNotFoundException or FileNotFoundException)
            return SnapshotDestinationFailure.Unavailable;
        var win32 = (uint)cause.HResult;
        if ((win32 & 0xffff0000) != 0x80070000) return SnapshotDestinationFailure.WriteFailed;
        return (win32 & 0xffff) switch
        {
            // Device, drive, network location, or path no longer available.
            3 or 15 or 20 or 21 or 53 or 55 or 64 or 67 or 1110 or 1112 or 1167 or 1201 => SnapshotDestinationFailure.Unavailable,
            5 or 19 or 65 => SnapshotDestinationFailure.AccessDenied,
            39 or 112 => SnapshotDestinationFailure.OutOfSpace,
            _ => SnapshotDestinationFailure.WriteFailed
        };
    }

    private static string Instructions(SnapshotDestinationFailure reason) => reason switch
    {
        SnapshotDestinationFailure.Unavailable => "The snapshot destination is unavailable. Reconnect the drive or choose another folder.",
        SnapshotDestinationFailure.AccessDenied => "The snapshot destination is read-only or access was denied. Choose a writable folder.",
        SnapshotDestinationFailure.OutOfSpace => "The snapshot destination is full. Free space there or choose another folder.",
        _ => "The snapshot could not be written to this location. Check that the folder is writable or choose another location."
    };
}
