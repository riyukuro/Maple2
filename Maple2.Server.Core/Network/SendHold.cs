namespace Maple2.Server.Core.Network;

/// <summary>
/// Wakes the thread that sends a connection's packets. Wakes that come before it looks count as one.
/// </summary>
internal sealed class SendSignal {
    private readonly object gate = new();
    private bool set;
    private bool waiting;
    // 1: a hold wakes this one when it ends (SendHold).
    private int held;

    public void Wake() {
        lock (gate) {
            if (set) return;
            set = true;
            if (waiting) {
                Monitor.Pulse(gate);
            }
        }
    }

    // The sender sent all it knows of.
    public bool Waits {
        get {
            lock (gate) return waiting && !set;
        }
    }

    public void Wait() {
        lock (gate) {
            waiting = true;
            while (!set) {
                Monitor.Wait(gate);
            }
            waiting = false;
            set = false;
        }
    }

    // False when a hold has it already: that one wakes it after this packet was queued.
    public bool Hold() => Interlocked.Exchange(ref held, 1) == 0;

    // No longer held before the wake: a packet queued from here on is held, and woken for, anew.
    public void EndHold() {
        Interlocked.Exchange(ref held, 0);
        Wake();
    }
}

/// <summary>
/// While a thread is in a hold (one update of a field), the packets it sends are queued as always, but each connection's
/// sender is woken once, at the end, and writes them together: with a hundred players on a map each step would else be a
/// wake and a write for every one of them. Only the wake is held: a packet keeps its place in the connection's queue, and
/// one that another thread sends meanwhile wakes the sender for all that waits.
/// </summary>
/// <remarks>
/// An update that takes long (a save, a busy machine) holds nothing back: what has waited for ten milliseconds is sent
/// by a thread that watches the holds. What is sent outside an update never waits.
/// </remarks>
public sealed class SendHold {
    // The longest wait for the end of an update (chosen here: below one frame of the client at 60 a second, and the pause
    // between two updates is longer), and how often the holds are looked at.
    private const int LIMIT_MS = 10;
    private const int STEP_MS = 5;
    internal static int LimitMs { get; set; } = LIMIT_MS; // tests change it

    [ThreadStatic] private static SendHold? own; // kept for the thread's next update
    [ThreadStatic] private static SendHold? current;

    private static readonly object Gate = new();
    private static readonly List<SendHold> Waiting = []; // the holds that may have something to send
    private static Thread? watcher;

    private readonly object mine = new(); // taken inside Gate, never around it
    private List<SendSignal> signals = [];
    private long since; // when the first of them was held
    private bool listed; // in Waiting

    internal static bool Active => current != null;

    /// <summary>Starts a hold on this thread. Every one is ended with <see cref="End"/>.</summary>
    public static void Begin() => current = own ??= new SendHold();

    /// <summary>Ends this thread's hold: what it sent goes out.</summary>
    public static void End() {
        SendHold? hold = current;
        current = null;
        hold?.Release();
    }

    // A packet was queued: the sender is woken now, or at the end of this thread's hold.
    internal static void Queued(SendSignal signal) {
        if (current is { } hold) {
            hold.Add(signal);
        } else {
            signal.Wake();
        }
    }

    private void Add(SendSignal signal) {
        if (!signal.Hold()) return;

        bool first;
        lock (mine) {
            first = signals.Count == 0;
            if (first) {
                since = Environment.TickCount64;
            }
            signals.Add(signal);
        }
        if (first) {
            Watch();
        }
    }

    private void Release() {
        List<SendSignal> ended;
        lock (mine) {
            if (signals.Count == 0) return;
            ended = signals;
            signals = new List<SendSignal>(ended.Count);
        }
        foreach (SendSignal signal in ended) {
            signal.EndHold();
        }
    }

    private void Watch() {
        lock (Gate) {
            if (listed) return;
            listed = true;
            Waiting.Add(this);
            if (watcher == null) {
                watcher = new Thread(WatchHolds) { Name = "SendHold", IsBackground = true };
                watcher.Start();
            } else if (Waiting.Count == 1) {
                Monitor.Pulse(Gate);
            }
        }
    }

    // Null: nothing waits. Else how long the first has waited.
    private long? Age() {
        lock (mine) {
            return signals.Count == 0 ? null : Environment.TickCount64 - since;
        }
    }

    private static void WatchHolds() {
        var late = new List<SendHold>();
        while (true) {
            lock (Gate) {
                while (Waiting.Count == 0) {
                    Monitor.Wait(Gate);
                }
            }
            Thread.Sleep(STEP_MS);

            lock (Gate) {
                for (int i = Waiting.Count - 1; i >= 0; i--) {
                    SendHold hold = Waiting[i];
                    long? age = hold.Age();
                    if (age < LimitMs - STEP_MS) continue; // the next look would be too late for the others
                    // Ended, or sent below. One that holds something from now on is listed again.
                    hold.listed = false;
                    Waiting.RemoveAt(i);
                    if (age != null) {
                        late.Add(hold);
                    }
                }
            }
            foreach (SendHold hold in late) {
                hold.Release();
            }
            late.Clear();
        }
    }
}
