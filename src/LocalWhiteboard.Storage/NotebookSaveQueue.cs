using System.Collections.Concurrent;
using LocalWhiteboard.Core;
using Microsoft.Data.Sqlite;
using static LocalWhiteboard.Storage.SqliteFormat;

namespace LocalWhiteboard.Storage;

public sealed record SaveState(long CommittedRevision, int PendingCount, Exception? Error, Exception? BackupError);

public sealed class NotebookSaveQueue : IAsyncDisposable
{
    private const int Capacity = 64;
    private const int PendingPointBudget = 8_000_000;
    private const long PendingImageBudget = 256L * 1024 * 1024;
    private static readonly ConcurrentDictionary<string, byte> ProcessAssetSweeps = new(StringComparer.OrdinalIgnoreCase);
    private readonly NotebookDatabase notebook;
    private readonly FileStream lease;
    private readonly object gate = new();
    private readonly Queue<SaveJob> jobs = new();
    private readonly List<FlushWaiter> waiters = [];
    private readonly SemaphoreSlim writerSignal = new(0, 1);
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task writes;
    private readonly Task backups;
    private readonly long startingRevision;
    private long lastSequence;
    private long committedSequence;
    private long committedRevision;
    private long acceptedRevision;
    private long queuedImageBytes;
    private long queuedPoints;
    private bool disposed;
    private Exception? failure;
    private Exception? backupFailure;

    internal NotebookSaveQueue(NotebookDatabase notebook, FileStream lease)
    {
        this.notebook = notebook;
        this.lease = lease;
        Notebook loaded;
        try
        {
            loaded = notebook.Load();
            startingRevision = committedRevision = acceptedRevision = loaded.Revision;
        }
        catch { lease.Dispose(); throw; }
        writes = Task.Run(() => WriteLoop(loaded));
        backups = Task.Run(BackupLoop);
    }

    public bool CanAccept
    {
        get { lock (gate) return !disposed && failure is null && jobs.Count < Capacity - 2 && queuedPoints < PendingPointBudget && queuedImageBytes < PendingImageBudget; }
    }

    public SaveState State
    {
        get { lock (gate) return GetState(); }
    }

    public event Action<SaveState>? StateChanged;

    public bool TryEnqueue(NotebookWrite write)
    {
        if (write.Notebook.Id != notebook.Id) throw new ArgumentException("The save is for a different notebook.", nameof(write));
        var imageBytes = write.Assets.IsDefaultOrEmpty ? 0L : write.Assets.Sum(asset => (long)asset.Bytes.Length);
        var points = write.Scenes.IsDefaultOrEmpty ? 0L : write.Scenes.Sum(scene => scene.Elements.Sum(element => (long)(element.Ink?.Points.Length ?? 0)));
        SaveState state;
        lock (gate)
        {
            if (disposed || jobs.Count == Capacity || queuedImageBytes + imageBytes > PendingImageBudget || queuedPoints + points > PendingPointBudget) return false;
            if (write.Notebook.Revision != acceptedRevision + 1)
                throw new InvalidOperationException("Enqueue notebook edits in revision order.");
            // Asset byte arrays are caller-owned. Clone at the worker boundary.
            if (!write.Assets.IsDefaultOrEmpty)
                write = write with { Assets = [.. write.Assets.Select(asset => asset with { Bytes = (byte[])asset.Bytes.Clone() })] };
            acceptedRevision = write.Notebook.Revision;
            queuedImageBytes += imageBytes;
            queuedPoints += points;
            jobs.Enqueue(new SaveJob(++lastSequence, write, null, imageBytes, points));
            WakeWriter();
            state = GetState();
        }
        Notify(state);
        return true;
    }

    public bool TryEnqueuePending(Guid pageId, Element stroke)
    {
        var points = stroke.Ink is { } ink && !ink.Points.IsDefault ? ink.Points.Length : 0;
        if (points == 0) return true;
        SaveState state;
        lock (gate)
        {
            if (disposed || jobs.Count >= Capacity - 2 || queuedPoints + points > PendingPointBudget) return false;
            queuedPoints += points;
            jobs.Enqueue(new SaveJob(++lastSequence, null, new PendingStroke(pageId, stroke), 0, points));
            WakeWriter();
            state = GetState();
        }
        Notify(state);
        return true;
    }

    public Task FlushAsync(long revision)
    {
        lock (gate)
        {
            if (disposed) return Task.FromException(new ObjectDisposedException(nameof(NotebookSaveQueue)));
            if (failure is not null) return Task.FromException(failure);
            if (revision > acceptedRevision) return Task.FromException(new InvalidOperationException("Some edits have not been accepted by the save queue."));
            if (committedSequence >= lastSequence && committedRevision >= revision) return Task.CompletedTask;
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add(new FlushWaiter(revision, lastSequence, completion));
            WakeWriter();
            return completion.Task;
        }
    }

    public void Retry()
    {
        SaveState state;
        lock (gate)
        {
            if (disposed || failure is null) return;
            failure = null;
            WakeWriter();
            state = GetState();
        }
        Notify(state);
    }

    public Task ExportRecoveryAsync(string destination, NotebookWrite? trailing = null)
    {
        SaveJob[] retained;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            retained = jobs.ToArray();
            if (trailing is not null && (trailing.Notebook.Id != notebook.Id || trailing.Notebook.Revision != acceptedRevision + 1))
                throw new ArgumentException("The remaining edit must immediately follow the accepted edits.", nameof(trailing));
        }
        if (trailing is { Assets.IsDefaultOrEmpty: false })
            trailing = trailing with { Assets = [.. trailing.Assets.Select(asset => asset with { Bytes = (byte[])asset.Bytes.Clone() })] };
        return Task.Run(() => NotebookDatabase.PublishSnapshot(notebook.Path, destination, connection =>
        {
            NotebookDatabase.NormalizePendingSnapshot(connection);
            var recentPages = new Dictionary<Guid, Scene>();
            var pending = new Dictionary<Guid, PendingStroke>();
            foreach (var job in retained)
            {
                if (job.Write is { } edit)
                {
                    NotebookDatabase.Commit(connection, edit, recentPages, allowAlreadyCommitted: true);
                    if (!edit.FinalizedStrokeIds.IsDefaultOrEmpty)
                    {
                        foreach (var finalized in edit.FinalizedStrokeIds) pending.Remove(finalized);
                    }
                }
                else if (job.Pending is { } recovery) pending[recovery.Stroke.Id] = recovery;
            }
            if (trailing is not null)
            {
                NotebookDatabase.Commit(connection, trailing, recentPages, allowAlreadyCommitted: true);
                if (!trailing.FinalizedStrokeIds.IsDefaultOrEmpty)
                {
                    foreach (var finalized in trailing.FinalizedStrokeIds) pending.Remove(finalized);
                }
            }
            foreach (var recovery in pending.Values) NotebookDatabase.PersistPending(connection, recovery);
        }, validateContent: true));
    }

    public async ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            foreach (var waiter in waiters) waiter.Completion.TrySetException(new ObjectDisposedException(nameof(NotebookSaveQueue)));
            waiters.Clear();
            shutdown.Cancel();
        }
        try
        {
            await Task.WhenAll(writes, backups).ConfigureAwait(false);
            if (committedRevision > startingRevision)
                await Task.Run(CheckBackup).ConfigureAwait(false);
        }
        finally
        {
            lease.Dispose();
            writerSignal.Dispose();
            shutdown.Dispose();
        }
    }

    private async Task WriteLoop(Notebook lastKnown)
    {
        var recentPages = new Dictionary<Guid, Scene>();
        SqliteConnection? connection = null;
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                try { await writerSignal.WaitAsync(shutdown.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                while (true)
                {
                    SaveJob job;
                    lock (gate)
                    {
                        if (disposed || failure is not null || !jobs.TryPeek(out job!)) break;
                    }
                    try
                    {
                        if (connection is null)
                        {
                            connection = Connect(notebook.Path, writable: true);
                            SweepUnusedAssets(connection);
                        }
                        if (job.Write is { } edit)
                        {
                            NotebookDatabase.Commit(connection, edit, recentPages, lastKnown: lastKnown);
                            lastKnown = edit.Notebook;
                        }
                        else NotebookDatabase.PersistPending(connection, job.Pending!);
                    }
                    catch (Exception exception)
                    {
                        connection?.Dispose();
                        connection = null;
                        SaveState failed;
                        lock (gate)
                        {
                            failure = exception;
                            foreach (var waiter in waiters) waiter.Completion.TrySetException(exception);
                            waiters.Clear();
                            failed = GetState();
                        }
                        Notify(failed);
                        break;
                    }
                    SaveState saved;
                    lock (gate)
                    {
                        jobs.Dequeue();
                        queuedImageBytes -= job.ImageBytes;
                        queuedPoints -= job.Points;
                        if (job.Write is not null) committedRevision = job.Write.Notebook.Revision;
                        committedSequence = job.Sequence;
                        foreach (var waiter in waiters.Where(waiter => waiter.Sequence <= committedSequence && waiter.Revision <= committedRevision))
                            waiter.Completion.TrySetResult();
                        waiters.RemoveAll(waiter => waiter.Completion.Task.IsCompleted);
                        saved = GetState();
                    }
                    Notify(saved);
                }
            }
        }
        finally { connection?.Dispose(); }
    }

    private void SweepUnusedAssets(SqliteConnection connection)
    {
        // Undo stacks live within the process. Clear orphaned assets once before any new edit can reference them.
        if (!ProcessAssetSweeps.TryAdd(notebook.Path, 0)) return;
        const string orphaned = "NOT EXISTS (SELECT 1 FROM elements WHERE elements.asset_hash=assets.hash)";
        try
        {
            if (Scalar<long>(connection, null, $"SELECT EXISTS(SELECT 1 FROM assets WHERE {orphaned})") == 1)
                Run(connection, null, $"DELETE FROM assets WHERE {orphaned}");
        }
        catch (SqliteException exception) { System.Diagnostics.Trace.TraceWarning("Embedded image cleanup deferred: SQLite {0}", exception.SqliteErrorCode); }
    }

    private async Task BackupLoop()
    {
        // Give an edit arriving just after startup a chance to commit before the first snapshot.
        var delay = TimeSpan.FromSeconds(2);
        while (!shutdown.IsCancellationRequested)
        {
            try { await Task.Delay(delay, shutdown.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            CheckBackup();
            delay = TimeSpan.FromMinutes(1);
        }
    }

    private void CheckBackup()
    {
        Exception? outcome = null;
        try { _ = notebook.RunAutomaticBackup(); }
        catch (Exception exception) { outcome = exception; }
        SaveState? state = null;
        lock (gate)
        {
            if (outcome is not null || backupFailure is not null)
            {
                backupFailure = outcome;
                state = GetState();
            }
        }
        if (state is not null) Notify(state);
    }

    private void WakeWriter()
    {
        if (writerSignal.CurrentCount == 0) writerSignal.Release();
    }

    private SaveState GetState() => new(committedRevision, jobs.Count, failure, backupFailure);

    private void Notify(SaveState state)
    {
        foreach (var observer in StateChanged?.GetInvocationList() ?? [])
        {
            try { ((Action<SaveState>)observer)(state); }
            catch (Exception exception) { System.Diagnostics.Trace.TraceError("A save status observer failed: {0}", exception.GetType().Name); }
        }
    }

    private sealed record SaveJob(long Sequence, NotebookWrite? Write, PendingStroke? Pending, long ImageBytes, long Points);
    private sealed record FlushWaiter(long Revision, long Sequence, TaskCompletionSource Completion);
}
