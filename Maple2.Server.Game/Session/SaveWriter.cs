using Serilog;

namespace Maple2.Server.Game.Session;

// The threads that write the sessions' saves (GameSession.Background.cs), in the order they were asked for. Threads of
// their own: a write waits for the World and the database, and the pool's threads would be held by it. They start when
// needed and end after a while without work.
internal static class SaveWriter {
    private const int MaxThreads = 8;
    private static readonly TimeSpan IdleTime = TimeSpan.FromSeconds(30);

    private static readonly object Lock = new();
    private static readonly Queue<Action> Waiting = new();
    private static int threads, idle;

    public static void Queue(Action write) {
        lock (Lock) {
            Waiting.Enqueue(write);
            if (idle >= Waiting.Count || threads >= MaxThreads) {
                Monitor.Pulse(Lock);
                return;
            }
            threads++;
        }
        new Thread(Run) { Name = "SaveWriter", IsBackground = true }.Start();
    }

    private static void Run() {
        while (true) {
            Action? write;
            lock (Lock) {
                while (!Waiting.TryDequeue(out write)) {
                    idle++;
                    bool woken = Monitor.Wait(Lock, IdleTime);
                    idle--;
                    if (!woken && Waiting.Count == 0) {
                        threads--;
                        return;
                    }
                }
            }
            try {
                write();
            } catch (Exception ex) {
                Log.Error(ex, "A save's write threw");
            }
        }
    }
}
