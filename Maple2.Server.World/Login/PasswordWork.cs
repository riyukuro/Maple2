namespace Maple2.Server.World.Login;

// Runs the password checks and hashes, which are slow on purpose (about half a second of one core each). They run on
// threads of their own, never on the thread pool that answers the login and game servers' calls, and at most Slots at
// once, so logins leave the other cores to the rest of the World. A bounded number waits for a slot; past it TryRun
// refuses, and the login is answered with a full server instead of waiting for minutes.
public sealed class PasswordWork {
    private const int WaitingPerSlot = 32;

    private readonly SemaphoreSlim slots;
    private readonly int limit;
    private int pending;

    public PasswordWork() : this(Math.Max(1, Environment.ProcessorCount / 2)) { }

    public PasswordWork(int slots, int waitingPerSlot = WaitingPerSlot) {
        Slots = slots;
        limit = slots * (1 + waitingPerSlot);
        this.slots = new SemaphoreSlim(slots, slots);
    }

    public int Slots { get; }

    // The work's result, or null when too many are waiting already (the work does not run then).
    public Task<T>? TryRun<T>(Func<T> work) {
        if (Interlocked.Increment(ref pending) > limit) {
            Interlocked.Decrement(ref pending);
            return null;
        }
        return Run(work);
    }

    private async Task<T> Run<T>(Func<T> work) {
        try {
            await slots.WaitAsync().ConfigureAwait(false);
            try {
                return await Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    .ConfigureAwait(false);
            } finally {
                slots.Release();
            }
        } finally {
            Interlocked.Decrement(ref pending);
        }
    }
}
