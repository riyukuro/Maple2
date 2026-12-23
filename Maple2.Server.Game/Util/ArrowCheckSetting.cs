namespace Maple2.Server.Game.Util;

// Whether the arrow checks refuse or only log: how far an arrow may have flown since the server last heard of it
// (SkillHitBudget.TakeStep), and the wall it ends at (SkillHitRules.StepBlocker).
public static class ArrowCheckSetting {
    // Environment variable: "log" (or "off", "0", "false") only logs what would be refused; anything else, or unset, refuses.
    public const string Option = "MS2_ARROW_CHECKS";

    public static bool Refuse { get; set; } = Parse(Environment.GetEnvironmentVariable(Option));

    public static bool Parse(string? value) => value?.Trim().ToLowerInvariant() is not ("log" or "off" or "0" or "false");
}

// The time a link held an arrow's earlier packet up, taken from an own LagBudget. One stall lets go of the packets of all
// arrows in flight at once, so the time drawn for one arrow counts for every arrow for EpisodeMs from then (chosen here);
// a longer hold-up in that time draws only what it is longer by, and does not start the time again.
public sealed class ArrowLag {
    public const long EpisodeMs = 1000;

    private readonly object mutex = new();
    private readonly LagBudget budget = new();
    private long drawn;
    private long episodeEnd = long.MinValue;

    public bool TryDraw(long ms, long now) {
        lock (mutex) {
            long had = now < episodeEnd ? drawn : 0;
            if (ms <= had) {
                return true;
            }
            if (!budget.TryDraw(ms - had, now)) {
                return false;
            }
            if (now >= episodeEnd) {
                episodeEnd = now + EpisodeMs;
            }
            drawn = ms;
            return true;
        }
    }
}
