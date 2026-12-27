using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using YuSwitch.Data;

namespace YuSwitch.Services;

/// <summary>
/// SQLite serializes writers. Share one durable commit across requests that are
/// already waiting, without delaying an idle gateway to fill a batch. Each
/// operation gets its own savepoint and a clean EF change tracker.
/// </summary>
internal sealed class BillingWriter(IDbContextFactory<AppDbContext> factory)
{
    private const int MaxBatch = 32;
    private readonly Queue<Write> _waiting = new();
    private bool _running;

    private abstract class Write(CancellationToken token)
    {
        public CancellationToken Token => token;
        public Exception? Failure { get; set; }
        public abstract Task<bool> ApplyAsync(AppDbContext db);
        public abstract void Finish(Exception? error);
    }

    private sealed class Write<T>(
        Func<AppDbContext, Task<(bool Commit, T Result)>> work, CancellationToken token) : Write(token)
    {
        public TaskCompletionSource<T> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T _result = default!;

        public override async Task<bool> ApplyAsync(AppDbContext db)
        {
            Token.ThrowIfCancellationRequested();
            var (commit, value) = await work(db);
            _result = value;
            return commit;
        }

        public override void Finish(Exception? error)
        {
            if (error is OperationCanceledException cancelled) Completion.TrySetCanceled(cancelled.CancellationToken);
            else if (error is not null) Completion.TrySetException(error);
            else Completion.TrySetResult(_result);
        }
    }

    public Task<T> ExecuteAsync<T>(Func<AppDbContext, Task<(bool Commit, T Result)>> work, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return Task.FromCanceled<T>(ct);
        var item = new Write<T>(work, ct);
        lock (_waiting)
        {
            _waiting.Enqueue(item);
            if (_running) return item.Completion.Task;
            _running = true;
        }
        // A long-running writer must not retain the first request's HttpContext.
        using (ExecutionContext.SuppressFlow()) _ = Task.Run(DrainAsync);
        return item.Completion.Task;
    }

    private async Task DrainAsync()
    {
        var batch = new List<Write>(MaxBatch);
        while (true)
        {
            lock (_waiting)
            {
                if (_waiting.Count == 0) { _running = false; return; }
                while (batch.Count < MaxBatch && _waiting.TryDequeue(out var item))
                    batch.Add(item);
            }

            Exception? failure = null;
            try { await CommitAsync(batch); }
            catch (Exception ex) { failure = ex; }
            // No caller may send a success response before the outer COMMIT.
            foreach (var item in batch) item.Finish(failure ?? item.Failure);
            batch.Clear();
        }
    }

    private async Task CommitAsync(List<Write> batch)
    {
        await using var db = await factory.CreateDbContextAsync();
        // External writers can still own the lock. Retry acquisition only,
        // never replay a batch after a failure of uncertain commit status.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await db.Database.BeginTransactionAsync();
                break;
            }
            catch (SqliteException ex) when (attempt < 2 && ex.SqliteErrorCode is 5 or 6)
            {
                await Task.Delay(Random.Shared.Next(15, 40));
            }
        }
        await using var tx = db.Database.CurrentTransaction!;
        if (batch.Count == 1)
        {
            if (await batch[0].ApplyAsync(db)) await tx.CommitAsync();
            else await tx.RollbackAsync();
            return;
        }

        foreach (var item in batch)
        {
            await tx.CreateSavepointAsync("request");
            bool commit = false;
            try { commit = await item.ApplyAsync(db); }
            catch (Exception ex) { item.Failure = ex; }
            if (!commit) await tx.RollbackToSavepointAsync("request");
            await tx.ReleaseSavepointAsync("request");
            db.ChangeTracker.Clear();
        }
        await tx.CommitAsync();
    }
}
