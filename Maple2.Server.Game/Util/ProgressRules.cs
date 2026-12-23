using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Maple2.Model.Game;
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
    JumpRate,
    EmoteRate,
    CheerRate,
    TalkReach,
    StorageReach,
    PickupHeight,
    RegionBreak,
    CubeSkill,
    FishingTime,
}

// A session's progress checks: one log gate for each, so a flood of one kind does not hide another.
public sealed class ProgressChecks {
    // The most jumps in the retail runs are 8 in 1 s, 18 in 5 s, 25 in 10 s and 67 in 60 s.
    public const int JumpBurst = 40;
    public const long JumpRefillMs = 250;
    // The client has no wait between two emotes: a key pressed again starts the next one at once (stateskill.cpp:1906).
    // So the rate is a hand's on the key, not that of the retail runs (at most 4 in 5 s). The burst is for packets a
    // slow line held back.
    public const int EmoteBurst = 20;
    public const long EmoteRefillMs = 250;
    // The concert dialog holds the fireworks and the cheer emotes back for 2 s each (UIMusicConcertDialog), so both
    // together come once a second. The burst is for packets a slow line held back.
    public const int CheerBurst = 10;
    public const long CheerRefillMs = 1000;

    private readonly ConcurrentDictionary<ProgressCheck, LogGate> gates = new();
    private readonly TokenBucket jumps = new(JumpBurst, JumpRefillMs);
    private readonly TokenBucket emotes = new(EmoteBurst, EmoteRefillMs);
    private readonly TokenBucket cheers = new(CheerBurst, CheerRefillMs);

    // Each takes one use at now (milliseconds of a steady clock) and returns whether it counts.
    public bool TakeJump(GameSession session, long now) => Take(session, jumps, ProgressCheck.JumpRate, "jumps", now);

    public bool TakeEmote(GameSession session, long now) => Take(session, emotes, ProgressCheck.EmoteRate, "emotes", now);

    public bool TakeCheer(GameSession session, long now) => Take(session, cheers, ProgressCheck.CheerRate, "concert cheers", now);

    private bool Take(GameSession session, TokenBucket bucket, ProgressCheck check, string name, long now) {
        return bucket.TryTake(now, out _) || !Refuses(session, check, $"more {name} than a player can make");
    }

    // A request the check found wrong: logs it (one line in LogGate.EveryMs for each check, with the count since the
    // last one) and returns whether the caller refuses it. Under "log" the caller goes on as if nothing was found.
    // GMs are checked as every player is.
    // An interpolated reason is made only for a request that gets a line.
    public bool Refuses(GameSession session, ProgressCheck check, [InterpolatedStringHandlerArgument("", nameof(check))] ref Reason reason) {
        return Refuses(session, check, reason.Count, reason.Count > 0 ? reason.Text() : "");
    }

    public bool Refuses(GameSession session, ProgressCheck check, string reason) => Refuses(session, check, ToLog(check), reason);

    // How many requests the line of this one stands for; 0 when it gets none.
    private int ToLog(ProgressCheck check) => gates.GetOrAdd(check, static _ => new LogGate()).Count(Environment.TickCount64);

    private static bool Refuses(GameSession session, ProgressCheck check, int count, string reason) {
        bool refuse = ProgressCheckSetting.Mode == ProgressCheckMode.Refuse;
        if (count > 0) {
            Log.Logger.ForContext<ProgressChecks>().Information("{Check} {Result}: {Reason}, {Player} ({CharacterId}) on map {MapId} ({Count} since the last line)",
                check, refuse ? "refused" : "not refused (log only)", reason, session.PlayerName, session.CharacterId, session.Field?.MapId ?? 0, count);
        }
        return refuse;
    }

    // The text of an interpolated reason: its parts are read and joined only when the request gets a log line.
    [InterpolatedStringHandler]
    public ref struct Reason {
        internal readonly int Count;
        private DefaultInterpolatedStringHandler text;

        public Reason(int literalLength, int formattedCount, ProgressChecks checks, ProgressCheck check, out bool logs) {
            Count = checks.ToLog(check);
            logs = Count > 0;
            text = logs ? new DefaultInterpolatedStringHandler(literalLength, formattedCount) : default;
        }

        public void AppendLiteral(string value) => text.AppendLiteral(value);

        public void AppendFormatted<T>(T value, string? format = null) => text.AppendFormatted(value, format);

        internal string Text() => text.ToStringAndClear();
    }
}
