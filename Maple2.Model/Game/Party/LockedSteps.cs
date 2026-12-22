namespace Maple2.Model.Game.Party;

// Steps under one lock whose side effects run after it is released. A step runs its body under the lock; the
// actions it defers go into one queue in step order (a step's actions are queued while it holds the lock, so a
// later step's never come before an earlier one's). Once the outermost step on a thread has released the lock it
// runs the queue, unless another thread is running it already: one thread at a time runs the effects, in order
// (rv42 MINOR 3), so a step can return before its effects ran. The effects run also when the body throws
// (rv42 MINOR 4); an effect that throws is passed to OnEffectError and the next one runs. A step inside a step
// only takes the lock again. Outside a step a deferred action runs at once. A step that deferred nothing runs no
// effect: it does not make another step's calls (under a lock its caller may hold).
public sealed class LockedSteps {
    private readonly object mutex = new();
    private readonly object queueLock = new();
    private readonly Queue<Action> pending = new();
    private bool draining;
    // Under the lock: how many steps deep its holder is, and whether one of them deferred an action.
    private int depth;
    private bool deferred;
    [ThreadStatic] private static LockedSteps? current;

    // Told of an effect that threw (World logs it).
    public Action<Exception>? OnEffectError { get; set; }

    public T Run<T>(Func<T> body) {
        using (Enter()) {
            return body();
        }
    }

    public void Run(Action body) => Run(() => {
        body();
        return true;
    });

    // A step as a block, in the place of a lock statement: using (steps.Enter()) { ... }.
    public Scope Enter() {
        Monitor.Enter(mutex);
        depth++;
        var scope = new Scope(this, current);
        current = this;
        return scope;
    }

    public readonly ref struct Scope {
        private readonly LockedSteps steps;
        private readonly LockedSteps? previous;

        internal Scope(LockedSteps steps, LockedSteps? previous) {
            this.steps = steps;
            this.previous = previous;
        }

        public void Dispose() {
            current = previous;
            bool drain = false;
            if (--steps.depth == 0) {
                drain = steps.deferred;
                steps.deferred = false;
            }
            Monitor.Exit(steps.mutex);
            if (drain) {
                steps.Drain();
            }
        }
    }

    public static void Defer(Action effect) {
        LockedSteps? steps = current;
        if (steps == null) {
            effect();
            return;
        }
        steps.deferred = true;
        lock (steps.queueLock) {
            steps.pending.Enqueue(effect);
        }
    }

    private void Drain() {
        lock (queueLock) {
            if (draining) {
                return;
            }
            draining = true;
        }
        while (true) {
            Action effect;
            lock (queueLock) {
                if (!pending.TryDequeue(out effect!)) {
                    draining = false;
                    return;
                }
            }
            try {
                effect();
            } catch (Exception ex) {
                try {
                    OnEffectError?.Invoke(ex);
                } catch (Exception) { }
            }
        }
    }

    // For a test: whether this thread holds the lock.
    public bool IsHeld => Monitor.IsEntered(mutex);
}
