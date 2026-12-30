namespace WinUninstaller.Services;

// Each execution lease owns one writer. An earlier failed write blocks every
// later checkpoint until recovery reopens the queue under a new lease.
internal sealed class QueueCheckpointWriter(Action<QueueJournalSnapshot> save)
{
    private readonly object _gate = new();
    private Task _pending = Task.CompletedTask;

    internal Task WriteAsync(QueueJournalSnapshot snapshot)
    {
        lock (_gate)
        {
            var previous = _pending;
            return _pending = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                save(snapshot);
            });
        }
    }

    internal static async Task<T> AfterCheckpointAsync<T>(Task saved, Func<Task<T>> launch, CancellationToken cancellation)
    {
        await saved;
        cancellation.ThrowIfCancellationRequested();
        return await launch();
    }

    internal Task DrainAsync() { lock (_gate) return _pending; }
}
