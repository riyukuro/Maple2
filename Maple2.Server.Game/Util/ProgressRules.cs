using System.Collections.Concurrent;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// Whether a request that counts for the player's progress and cannot be an honest client's is refused or only logged.
public enum ProgressCheckMode {
    Refuse,
    LogOnly,
}

public static class ProgressCheckSetting {
    // Environment variable: "log" only logs; anything else, or unset, refuses.
    public const string Option = "MS2_PROGRESS_CHECKS";

    // Set once from the environment; the tests set it for the log-only path.
    public static ProgressCheckMode Mode { get; internal set; } = Parse(Environment.GetEnvironmentVariable(Option));

    public static ProgressCheckMode Parse(string? value) {
        return string.Equals(value?.Trim(), "log", StringComparison.OrdinalIgnoreCase) ? ProgressCheckMode.LogOnly : ProgressCheckMode.Refuse;
    }
}

public enum ProgressCheck {
    MovieAnswer,
}

// A session's progress checks: one log gate for each, so a flood of one kind does not hide another.
public sealed class ProgressChecks {
    private readonly ConcurrentDictionary<ProgressCheck, LogGate> gates = new();

    // A request the check found wrong: logs it (one line in LogGate.EveryMs for each check, with the count since the
    // last one) and returns whether the caller refuses it. Under "log" the caller goes on as if nothing was found.
    // GMs are checked as every player is.
    public bool Refuses(GameSession session, ProgressCheck check, string reason) {
        bool refuse = ProgressCheckSetting.Mode == ProgressCheckMode.Refuse;
        if (gates.GetOrAdd(check, _ => new LogGate()).Count(Environment.TickCount64) is > 0 and int count) {
            Log.Logger.ForContext<ProgressChecks>().Information("{Check} {Result}: {Reason}, {Player} ({CharacterId}) on map {MapId} ({Count} since the last line)",
                check, refuse ? "refused" : "not refused (log only)", reason, session.PlayerName, session.CharacterId, session.Field?.MapId ?? 0, count);
        }
        return refuse;
    }
}
