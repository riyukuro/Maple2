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
    // Positions from the place before the server's move are known as such for this long: a line that stood still for some
    // seconds brings them after the grace time.
    public const long OldPlaceMs = 10000;
    // A player's fast moves are logged once in this long, with their count.
    public const long LogEveryMs = 10000;

    // With MS2_MOVE_CHECKS=enforce a player is sent back at most once in this long (MoveWindow.PullBackDue); the
    // positions in between are measured from the place sent back to all the same (MoveWindow.PulledBack).
    public const long PullBackEveryMs = 500;

    // The most a client goes on foot in a second at movement speed 100, with room for positions sent in bursts.
    public const float WalkPerSecond = 350f * 1.25f;
    // What MaxDistance leaves for anything but the walk: moves the server knows of (MoveWindow.Allow) raise the bound
    // only by what they need beyond it.
    public const float KnownMoveRoom = MaxDistance - WalkPerSecond;
    // A move the server knows of counts for this long on top of its own time: until the client has heard of it, has
    // moved, and the last of its positions has come and left the window.
    public const long KnownMoveMs = ServerMoveGraceMs + WindowMs;
    // A higher bound (a faster ride, a speed buff) holds this long after it is gone: the client hears of the end
    // later, and the window still has positions from before.
    public const long BoundHoldMs = KnownMoveMs;
    // How far from the npc a player that holds on to it may be: the hold node of a large one stands off its position,
    // and a flying one goes up to 5,400 units a second while the player's positions are on their way.
    public const float HoldReach = 3000f;

    // The client moves a player at its speed times CalcMsiR of the move speed stat (the stat / 100 clipped to
    // 0.07 .. 1.7, RideSpeed.MaxMoveRate): the window's distance grows with the stat above 100, never below
    // MaxDistance.
    public static float FootMaxDistance(double moveSpeedStat) {
        double rate = double.IsFinite(moveSpeedStat) ? Math.Clamp(moveSpeedStat / 100d, 1d, RideSpeed.MaxMoveRate) : 1d;
        return (float) (MaxDistance * rate);
    }

    // How far a push moves the player at most (PC::vfunc_107, pc.cpp): the push's distance, but for type 4, which goes
    // all the way to the point of the hit.
    public static float PushDistance(int type, float distance, float toHitPoint) {
        float push = float.IsFinite(distance) ? Math.Max(0, distance) : 0;
        return type == 4 && float.IsFinite(toHitPoint) ? Math.Max(push, toHitPoint) : push;
    }

    // The height is not counted: a fall is faster than any move on the ground.
    public static float Distance(Vector3 from, Vector3 to) => Vector2.Distance(new Vector2(from.X, from.Y), new Vector2(to.X, to.Y));

    public static bool TooFar(Vector3 from, Vector3 to, float maxDistance = MaxDistance) => Distance(from, to) > maxDistance;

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

    // The moves the server knows of that have not run out yet, summed: how far they move the player.
    private float known;
    private long knownUntil = long.MinValue;
    private float highest; // the highest bound within MoveRules.BoundHoldMs
    private long highestUntil = long.MinValue;

    // A move the server knows of (a push of a hit it sent, the way of a skill it took). forMs: how long the move itself lasts.
    public void Allow(float distance, long now, long forMs = 0) {
        if (!(distance > 0) || !float.IsFinite(distance)) {
            return;
        }
        lock (mutex) {
            known = (now < knownUntil ? known : 0) + distance;
            knownUntil = Math.Max(knownUntil, now + Math.Max(0, forMs) + MoveRules.KnownMoveMs);
        }
    }

    // A position the server can place without the client's word (next to the npc the player holds on to): the ones
    // after it are measured from there.
    public void Carried(int tick, Vector3 position, long now) {
        lock (mutex) {
            samples.Clear();
            quiet = null;
            samples.Enqueue((tick, position, now));
            moved = null;
            graceUntil = long.MinValue;
            lastPosition = position;
            lastTick = tick;
            lastNow = now;
        }
    }

    // The bound now: the caller's or the highest one of a moment ago, and what the moves the server knows of need beyond
    // the room it has for them.
    private float Bound(float maxDistance, long now) {
        if (maxDistance >= highest || now >= highestUntil) {
            highest = maxDistance;
            highestUntil = now + MoveRules.BoundHoldMs;
        }
        return now < knownUntil ? highest + Math.Max(0, known - MoveRules.KnownMoveRoom) : highest;
    }

    // Where the server moved the player to and when, until its positions come from there, and the last position before.
    private (Vector3 To, long Now)? moved;
    private Vector3? movedFrom;
    private Vector3? lastPosition;

    // The server moved the player: the positions kept are of the old place. to: where, when known: the client's next
    // positions are from the old place or from there, however late they come (Settles).
    public void ServerMoved(long now, Vector3? to = null) {
        lock (mutex) {
            samples.Clear();
            quiet = null;
            graceUntil = now + MoveRules.ServerMoveGraceMs;
            movedFrom = lastPosition;
            moved = to is { } place ? (place, now) : null;
        }
    }

    // After a server move with a known place. False: the position is not measured, as it is still one from the old place
    // (held up on the line for up to MoveRules.OldPlaceMs) or within the grace time. True: it is measured from the new
    // place on, which is also where a player that went anywhere else is put back to.
    private bool Settles(int tick, Vector3 position, long now, float bound) {
        if (moved is not { } move) {
            return now >= graceUntil;
        }
        float walk = MoveRules.QuietMaxDistance(bound, now - move.Now, 0, true);
        float toNew = MoveRules.Distance(move.To, position);
        float toOld = movedFrom is { } old ? MoveRules.Distance(old, position) : float.MaxValue;
        bool there = toNew <= toOld && toNew <= walk;
        if (!there && (now < graceUntil || toOld <= walk && now - move.Now < MoveRules.OldPlaceMs)) {
            return false;
        }
        moved = null;
        graceUntil = long.MinValue;
        samples.Clear();
        quiet = (tick, move.To, move.Now);
        return true;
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
            moved = null;
            lastPosition = back;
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
    // maxDistance: the bound for this window (a ride's is RideSpeed.MaxDistance), raised by Bound.
    public Vector3? Add(int tick, Vector3 position, long now, LagBudget? lag = null, bool clockFast = false, float maxDistance = MoveRules.MaxDistance) {
        lock (mutex) {
            return AddLocked(tick, position, now, lag, clockFast, maxDistance);
        }
    }

    // Whether Add would take the position as near enough, without taking it: for the early copy of a record
    // (ExtensionCommand.RemoteMotion), which is measured itself when it comes in its sync.
    public bool Near(Vector3 position, long now, float maxDistance = MoveRules.MaxDistance) {
        lock (mutex) {
            if (now < graceUntil || moved != null) {
                return true;
            }
            if (samples.Count > 0) {
                return !MoveRules.TooFar(samples.Peek().Position, position, Bound(maxDistance, now));
            }
            return quiet is not { } last
                || !MoveRules.TooFar(last.Position, position, MoveRules.QuietMaxDistance(Bound(maxDistance, now), now - last.Now, 0, true));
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
        float bound = Bound(maxDistance, now);
        if (!Settles(tick, position, now, bound)) {
            samples.Clear();
            quiet = null;
            lastPosition = position;
            return null;
        }
        lastPosition = position;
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
            // Positions held up for longer than the lag budget gives arrive within the window with ticks over a longer
            // time: the bound is that time's, as after a quiet time. The ticks are the server's time over the session
            // (ClockRate); once they run fast the arrivals alone count.
            int span = clockFast || lag == null ? 0 : unchecked(tick - samples.Peek().Tick);
            if (MoveRules.TooFar(samples.Peek().Position, position, bound * Math.Max(1f, span / (float) MoveRules.WindowMs))) {
                from = samples.Peek().Position;
            }
        } else if (quiet is { } last
                   && MoveRules.TooFar(last.Position, position, MoveRules.QuietMaxDistance(bound, now - last.Now, unchecked(tick - last.Tick), clockFast))) {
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
