namespace Maple2.Lab;

/// <summary>
/// Budget hits per script owner. CooldownHits hits inside CooldownWindow start a cooldown of CooldownLength,
/// during which the owner's scripts do not run. Shared by all rooms, so it is thread-safe.
/// </summary>
public sealed class LabCooldowns {
    private readonly TimeProvider time;
    private readonly LabBudget budget;
    private readonly object gate = new();
    private readonly Dictionary<long, Entry> entries = new();

    private sealed class Entry {
        public readonly Queue<DateTimeOffset> Hits = new();
        public DateTimeOffset Until;
    }

    public LabCooldowns(LabBudget? budget = null, TimeProvider? time = null) {
        this.budget = budget ?? LabBudget.Default;
        this.time = time ?? TimeProvider.System;
    }

    /// <summary>True while the owner is cooling down; left is the time remaining.</summary>
    public bool IsCoolingDown(long owner, out TimeSpan left) {
        lock (gate) {
            left = TimeSpan.Zero;
            if (!entries.TryGetValue(owner, out Entry? entry)) {
                return false;
            }
            DateTimeOffset now = time.GetUtcNow();
            if (entry.Until <= now) {
                return false;
            }
            left = entry.Until - now;
            return true;
        }
    }

    /// <summary>Records one budget hit. Returns true when this hit started a cooldown.</summary>
    public bool RecordHit(long owner) {
        lock (gate) {
            DateTimeOffset now = time.GetUtcNow();
            if (!entries.TryGetValue(owner, out Entry? entry)) {
                entry = new Entry();
                entries[owner] = entry;
            }
            while (entry.Hits.Count > 0 && now - entry.Hits.Peek() >= budget.CooldownWindow) {
                entry.Hits.Dequeue();
            }
            entry.Hits.Enqueue(now);
            if (entry.Hits.Count < budget.CooldownHits) {
                return false;
            }
            entry.Hits.Clear();
            entry.Until = now + budget.CooldownLength;
            return true;
        }
    }
}
