using System.Numerics;

namespace Maple2.Server.Game.Util;

// A bound on how far a player's own position syncs move it. Every number here is chosen here.
public static class MoveRules {
    // The time the distance is measured over, by the tick the client sends with each position. A position stays
    // in the window for that long by its arrival as well, so ticks that run fast do not shorten it; positions
    // that were held up and arrive together leave it by their ticks for as long as the session's LagBudget for
    // moves holds the time they arrive early by.
    public const int WindowMs = 1000;
    // Walking is 350 units a second at movement speed 100. In KMS2 two positions 1 s apart lie within 1,726 units
    // (half within 346, 99 in 100 within 748, 999 in 1000 within 1,011), but for the moves the server makes
    // itself. Mounts are not told apart.
    public const float MaxDistance = 1800f;
    // After the server moves the player itself, positions are not measured for this long: the client still sends
    // from the old place for a moment.
    public const long ServerMoveGraceMs = 2000;
    // A player's fast moves are logged once in this long, with their count.
    public const long LogEveryMs = 10000;

    // With MS2_MOVE_CHECKS=enforce a player is sent back at most once in this long (MoveWindow.PullBackDue); the
    // positions in between are measured from the place sent back to all the same (MoveWindow.PulledBack).
    public const long PullBackEveryMs = 500;

    // The client moves a player at its speed times CalcMsiR of the move speed stat (the stat / 100 clipped to
    // 0.07 .. 1.7, RideSpeed.MaxMoveRate): the window's distance grows with the stat above 100, never below
    // MaxDistance.
    public static float FootMaxDistance(double moveSpeedStat) {
        double rate = double.IsFinite(moveSpeedStat) ? Math.Clamp(moveSpeedStat / 100d, 1d, RideSpeed.MaxMoveRate) : 1d;
        return (float) (MaxDistance * rate);
    }

    // The height is not counted: a fall is faster than any move on the ground.
    public static bool TooFar(Vector3 from, Vector3 to, float maxDistance = MaxDistance) {
        return Vector2.Distance(new Vector2(from.X, from.Y), new Vector2(to.X, to.Y)) > maxDistance;
    }

    // After a quiet time (no position for longer than the window) the next position is measured from the last
    // one, with the bound of the time between them: maxDistance for each WindowMs. The time is the larger of
    // the arrivals' and the ticks' (the ticks' only while the client's clock does not run fast), so a position
    // held up on the link does not shorten it.
    public static float QuietMaxDistance(float maxDistance, long arrivalMs, long tickMs, bool clockFast) {
        long elapsed = Math.Max(arrivalMs, clockFast ? 0 : tickMs);
        return maxDistance * Math.Max(1f, elapsed / (float) WindowMs);
    }
}

// Whether a fast move is only logged or also refused: the position is not passed on to the other players and the
// player is put back where the window started (PortalPacket.MoveByPortal). Rides only log either way.
public enum MoveCheckMode {
    LogOnly,
    Enforce,
}

public static class MoveCheckSetting {
    // Environment variable: "enforce" refuses; anything else, or unset, only logs.
    public const string Option = "MS2_MOVE_CHECKS";

    // Set once from the environment; the tests set it for a handler test of the enforce path.
    public static MoveCheckMode Mode { get; internal set; } = Parse(Environment.GetEnvironmentVariable(Option));

    public static bool Enforce => Mode == MoveCheckMode.Enforce;

    public static MoveCheckMode Parse(string? value) {
        return string.Equals(value?.Trim(), "enforce", StringComparison.OrdinalIgnoreCase) ? MoveCheckMode.Enforce : MoveCheckMode.LogOnly;
    }
}

// The positions a client synced within the last MoveRules.WindowMs. Locked: the server's own moves can come from
// another thread than the syncs.
public sealed class MoveWindow {
    private readonly object mutex = new();
    private long nextLog = long.MinValue;
    private int unlogged;
    private int fast;

    // How many positions were further than the bound so far.
    public int Fast {
        get {
            lock (mutex) {
                return fast;
            }
        }
    }

    private readonly Queue<(int Tick, Vector3 Position, long Now)> samples = new();
    private long granted; // the time drawn from the lag budget for the positions leaving the window now
    private long grantedAt;
    private int lastTick;
    private long lastNow;
    private long graceUntil = long.MinValue;
    // The last position to leave the window, while none is left in it: the next one is measured from it
    // (MoveRules.QuietMaxDistance).
    private (int Tick, Vector3 Position, long Now)? quiet;

    private long lastPullBack = long.MinValue;

    // The server moved the player: the positions kept are of the old place.
    public void ServerMoved(long now) {
        lock (mutex) {
            samples.Clear();
            quiet = null;
            graceUntil = now + MoveRules.ServerMoveGraceMs;
        }
    }

    // MS2_MOVE_CHECKS=enforce refused a position and puts the player back at back: the next position is measured
    // from back (as after a quiet time, from the last tick taken), with no grace time. A client that does not
    // follow the pull-back has its positions found fast again and not passed on; the honest client's positions
    // written before it got the move are dropped by their sync number (SyncNumberRules). Called after the
    // pull-back packet is written (PortalPacket.MoveByPortal starts a grace time this ends).
    public void PulledBack(Vector3 back, long now) {
        lock (mutex) {
            samples.Clear();
            quiet = (lastTick, back, now);
            graceUntil = long.MinValue;
        }
    }

    // Whether the pull-back packet is sent now: at most once in MoveRules.PullBackEveryMs, so a client that keeps
    // sending far positions is not answered with a move for each.
    public bool PullBackDue(long now) {
        lock (mutex) {
            if (lastPullBack != long.MinValue && now - lastPullBack < MoveRules.PullBackEveryMs) {
                return false;
            }
            lastPullBack = now;
            return true;
        }
    }

    // Counts a fast move; returns how many to log now (those since the last line), 0 when a line was logged less
    // than MoveRules.LogEveryMs ago.
    public int CountFast(long now) {
        lock (mutex) {
            unlogged++;
            if (now < nextLog) {
                return 0;
            }
            nextLog = now + MoveRules.LogEveryMs;
            int count = unlogged;
            unlogged = 0;
            return count;
        }
    }

    // Takes a synced position. Returns the position of up to MoveRules.WindowMs before when this one is further
    // from it than MoveRules.MaxDistance, and starts again from this one then.
    // tick: the client's tick of the position. now: the server's clock. lag: the budget for positions that arrive
    // early; with none the client's ticks alone count. clockFast: the client's ticks run fast (ClockRate), so
    // nothing is drawn and the arrivals alone count.
    // maxDistance: the bound for this window (a ride's is RideSpeed.MaxDistance).
    public Vector3? Add(int tick, Vector3 position, long now, LagBudget? lag = null, bool clockFast = false, float maxDistance = MoveRules.MaxDistance) {
        lock (mutex) {
            return AddLocked(tick, position, now, lag, clockFast, maxDistance);
        }
    }

    // Whether Add would take the position as near enough, without taking it: for the early copy of a record
    // (ExtensionCommand.RemoteMotion), which is measured itself when it comes in its sync.
    public bool Near(Vector3 position, long now, float maxDistance = MoveRules.MaxDistance) {
        lock (mutex) {
            if (now < graceUntil) {
                return true;
            }
            if (samples.Count > 0) {
                return !MoveRules.TooFar(samples.Peek().Position, position, maxDistance);
            }
            return quiet is not { } last
                || !MoveRules.TooFar(last.Position, position, MoveRules.QuietMaxDistance(maxDistance, now - last.Now, 0, true));
        }
    }

    // Whether the oldest position, out of the window by its tick, is out of it by its arrival too, or the budget
    // gives the time missing. The time drawn runs off with the server's clock: positions of one burst draw once.
    private bool Leaves(long arrived, long now, LagBudget? lag, bool clockFast) {
        long need = MoveRules.WindowMs - (now - arrived);
        if (lag == null || need <= 0) {
            return true;
        }
        long have = Math.Max(0, granted - (now - grantedAt));
        if (need <= have) {
            return true;
        }
        if (clockFast || !lag.TryDraw(need - have, now)) {
            return false;
        }
        granted = need;
        grantedAt = now;
        return true;
    }

    private Vector3? AddLocked(int tick, Vector3 position, long now, LagBudget? lag, bool clockFast, float maxDistance) {
        if (now < graceUntil) {
            samples.Clear();
            quiet = null;
            return null;
        }
        // A tick that runs backwards (a time sync answer that was held up sets the client's ticks back) keeps the
        // window: the positions in it are moved back with the ticks, so that this one lies after the last one by
        // the time between their arrivals.
        int step = unchecked(tick - lastTick);
        if (samples.Count > 0 && step < 0) {
            int shift = unchecked(step - (int) Math.Clamp(now - lastNow, 0, MoveRules.WindowMs + 1));
            for (int i = samples.Count; i > 0; i--) {
                (int Tick, Vector3 Position, long Now) sample = samples.Dequeue();
                samples.Enqueue((unchecked(sample.Tick + shift), sample.Position, sample.Now));
            }
        }
        lastTick = tick;
        lastNow = now;
        while (samples.Count > 0 && unchecked(tick - samples.Peek().Tick) > MoveRules.WindowMs && Leaves(samples.Peek().Now, now, lag, clockFast)) {
            (int Tick, Vector3 Position, long Now) left = samples.Dequeue();
            if (samples.Count == 0) {
                quiet = left;
            }
        }

        Vector3? from = null;
        if (samples.Count > 0) {
            if (MoveRules.TooFar(samples.Peek().Position, position, maxDistance)) {
                from = samples.Peek().Position;
            }
        } else if (quiet is { } last
                   && MoveRules.TooFar(last.Position, position, MoveRules.QuietMaxDistance(maxDistance, now - last.Now, unchecked(tick - last.Tick), clockFast))) {
            from = last.Position;
        }
        quiet = null;
        if (from != null) {
            samples.Clear();
            fast++;
        }
        samples.Enqueue((tick, position, now));
        return from;
    }
}
