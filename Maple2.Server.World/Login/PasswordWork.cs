using System.Diagnostics;
using Maple2.Server.Core.Modules;

namespace Maple2.Server.World.Login;

// Runs the password checks and hashes, which are slow on purpose (about half a second of one core each). They run on
// threads of their own, never on the thread pool that answers the login and game servers' calls, and at most Slots at
// once, so logins leave the other cores to the rest of the World.
//
// A check waits for a slot only as long as its answer still reaches the player: the login and web servers give up on the
// World after DefaultDeadline.World. So the line has as many places as checks end within Budget, by the time the last
// ones took, and past them TryRun refuses at once. Without that a storm of logins kept the World busy with checks whose
// callers were gone, and nearly nobody got in. A check that is late all the same, or whose caller went away while it
// waited, is cancelled before it starts.
//
// An address gets a further place only while more are free than it has: one address alone ends at half of them, and the
// last free ones go to those that have none. So neither one address nor a few can fill the line for everybody else.
public sealed class PasswordWork {
    private const int WaitingPerSlot = 32;
    private const double FirstCheckMs = 500;
    // What is left of the callers' deadline for the rest of the login.
    private static readonly TimeSpan Rest = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DefaultBudget = DefaultDeadline.World.Wait - Rest;

    private readonly object mutex = new();
    private readonly SemaphoreSlim slots;
    private readonly int waitingPerSlot;
    private readonly TimeSpan budget;
    private readonly Func<long> nowMs;
    private readonly Dictionary<string, int> byAddress = new(StringComparer.Ordinal);
    private int pending;
    private double checkMs;

    public PasswordWork() : this(Math.Max(1, Environment.ProcessorCount / 2)) { }

    public PasswordWork(int slots, int waitingPerSlot = WaitingPerSlot, TimeSpan? budget = null, Func<long>? nowMs = null) {
        Slots = slots;
        this.slots = new SemaphoreSlim(slots, slots);
        this.waitingPerSlot = waitingPerSlot;
        this.budget = budget ?? DefaultBudget;
        this.nowMs = nowMs ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
        checkMs = Math.Min(FirstCheckMs, LongestMs);
    }

    public int Slots { get; }

    // The checks that may be under way, running or waiting.
    public int Places {
        get {
            lock (mutex) {
                return PlacesNow();
            }
        }
    }

    // One check that took long (a machine that stood still) must not close the line: no check counts as more than this.
    private double LongestMs => budget.TotalMilliseconds / 4;

    private int PlacesNow() => Slots * (int) Math.Clamp(budget.TotalMilliseconds / Math.Max(1, checkMs), 1, 1 + waitingPerSlot);

    // Whether TryRun would take a check of the address now. Asked before anything is looked up, so a refusal tells nothing
    // and costs nothing; the place may be gone by the time of the check.
    public bool HasPlace(string address = "") {
        lock (mutex) {
            return HasPlaceNow(address);
        }
    }

    private bool HasPlaceNow(string address) => byAddress.GetValueOrDefault(address) < PlacesNow() - pending;

    // The work's result, or null when there is no place for it. The task is cancelled when the work did not run: its turn
    // came too late, or its caller was gone. address: what the places are shared by (AddressKey), "" for no share.
    public Task<T>? TryRun<T>(Func<T> work, string address = "", CancellationToken gone = default) {
        lock (mutex) {
            if (!HasPlaceNow(address)) {
                return null;
            }
            if (address.Length > 0) {
                byAddress[address] = byAddress.GetValueOrDefault(address) + 1;
            }
            pending++;
        }
        return Run(work, address, nowMs(), gone);
    }

    private async Task<T> Run<T>(Func<T> work, string address, long since, CancellationToken gone) {
        try {
            if (!await slots.WaitAsync(budget, gone).ConfigureAwait(false)) {
                throw new OperationCanceledException("No slot in time");
            }
            try {
                gone.ThrowIfCancellationRequested();
                long start = nowMs();
                if (start - since + CheckMs() > budget.TotalMilliseconds) {
                    throw new OperationCanceledException("Too late to start");
                }
                T result = await Task.Factory.StartNew(work, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)
                    .ConfigureAwait(false);
                Took(nowMs() - start);
                return result;
            } finally {
                slots.Release();
            }
        } finally {
            Leave(address);
        }
    }

    private double CheckMs() {
        lock (mutex) {
            return checkMs;
        }
    }

    private void Took(long ms) {
        lock (mutex) {
            checkMs += (Math.Min(ms, LongestMs) - checkMs) / 4;
        }
    }

    private void Leave(string address) {
        lock (mutex) {
            pending--;
            if (address.Length == 0) {
                return;
            }
            int own = byAddress[address] - 1;
            if (own > 0) {
                byAddress[address] = own;
            } else {
                byAddress.Remove(address);
            }
        }
    }
}
