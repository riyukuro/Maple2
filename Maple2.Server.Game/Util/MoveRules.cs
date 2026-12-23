using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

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

    // While moves are refused a player is sent back at most once in this long (MoveWindow.PullBackDue); the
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

    // The way a player may go in this long, beside the window's bound, which leaves room for a skill's or a push's way in
    // one second and so is five times a walk. The way is counted along the positions: MovePerSecond comes back each
    // second (by the arrivals, so a line that stood still gives it all at once), a move the server knows of on top.
    public const long BudgetMs = 10000;
    // The most that the moves the server knows of add on top.
    public const float BudgetKnownMax = 4000f;
    // The room for the client's bursts and rounding.
    public const float BudgetSlack = 1.25f;
    // A line that brought nothing for longer than the window brings the way of all that time at once: the budget and the
    // window take it on top for this long after the first position, for at most LongestGapMs of silence. It is the way a
    // player goes in that time anyway.
    public const long LateMs = 2000;
    public const long LongestGapMs = 30_000;

    // A skill's motion of more than one pass (loopCount) moves its caster in each. In the recorded play the longest of them
    // (48 passes of 600) moved it 1,908 units in 4 s: the passes counted on top of the first are these.
    public const int MostPasses = 3;

    // On a moving object of the map the player goes with it, at its moveDistance in its moveDuration (CBreakableObject,
    // breakableobject.cpp:419). One that does not go back (moveRoundType 1) starts again at its base, all the way at once.
    public static float ObjectSpeed(float moveDistance, float moveDuration, int moveRoundType) {
        float speed = moveDuration > 0 ? Math.Abs(moveDistance) / moveDuration : 0;
        return float.IsFinite(speed) ? moveRoundType == 1 ? 2 * speed : speed : 0;
    }

    // A single step this long, and this many times what the player goes in the time between the two positions, is tested
    // against the map's walls. Steps of casts, hits and grabs are as long.
    public const float LongStep = 600f;
    public const float LongStepFactor = 3f;

    // A rise within a second with nothing behind it. A jump rises up to 456 units, a slope 463, a cast 569 in the recorded
    // play of both clients.
    public const float ClimbHeight = 900f;

    // Farther outside the map's box than any place of a map: the waiting rooms of 61000007 lie 7,522 units off it.
    public const float FarOutside = 10000f;

    // How far a cast moves its caster at most: each motion by its movedistance, else its keyMove, or all the way to the target
    // the client picked where the skill moves to it (autoTargetUseMove; CSkillRecord, skillrecord.cpp:281).
    public static float CastDistance(SkillMetadataLevel skill) {
        float target = skill.AutoTargeting is { UseMove: true } aim && float.IsFinite(aim.MaxDistance) ? aim.MaxDistance : 0;
        float way = 0;
        foreach (SkillMetadataMotion motion in skill.Motions) {
            SkillMetadataMotionProperty property = motion.MotionProperty;
            float once = Math.Max(Math.Abs(property.MoveDistance), Math.Abs(property.KeyMove));
            way += Math.Max(once, target) + once * Math.Clamp(property.LoopCount, 0, MostPasses);
        }
        return way;
    }

    // The states that move a player up, or place it, themselves.
    public static bool Climbs(ActorState state) => state is ActorState.JumpTo or ActorState.Ladder or ActorState.Rope or ActorState.Hit
        or ActorState.Push or ActorState.Swim or ActorState.SwimDash or ActorState.Climb or ActorState.Glide or ActorState.Hold
        or ActorState.Ride or ActorState.Transform or ActorState.Float or ActorState.GrabTarget or ActorState.Warp;

    // How far a player goes on foot in a second in this state, with the room. A glide is 7 (700 units a second) in the
    // fastest rows (glidedata.xml), the swim dash 5.4 (swimDashSpeed), a walk or swim 3.5 and less.
    // swimRate: what special ability 3 adds in the water (the client's own speed there is times 1 + it, PC::vfunc_95).
    public static float FootPerSecond(ActorState state, double moveSpeedStat, double swimRate = 0) {
        float speed = state switch {
            ActorState.Glide => 700f,
            ActorState.SwimDash => 540f,
            _ => 350f,
        };
        if (state is (ActorState.Swim or ActorState.SwimDash) && swimRate > 0 && double.IsFinite(swimRate)) {
            speed *= 1f + (float) swimRate;
        }
        return FootMaxDistance(moveSpeedStat) / MaxDistance * speed * BudgetSlack;
    }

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

// What a position was found by, each counted and logged on its own (MoveLog).
public enum MoveFinding {
    InASecond,
    InTenSeconds,
    OutsideTheMap,
    AfterAServerMove, // neither where the server moved the player to nor where it was: not passed on
    FastClock, // the ones from here on are only logged
    Climb,
    ThroughAWall,
}

// How often each finding came up for a player: a line for each kind once in MoveRules.LogEveryMs, with the count.
public sealed class MoveLog {
    private static readonly int Kinds = Enum.GetValues<MoveFinding>().Length;
    private readonly long[] next = Enumerable.Repeat(long.MinValue, Kinds).ToArray();
    private readonly int[] unlogged = new int[Kinds];

    // Counts one; how many to log now (those since the kind's last line), 0 when it had a line a moment ago.
    public int Count(MoveFinding kind, long now) {
        lock (next) {
            unlogged[(int) kind]++;
            if (now < next[(int) kind]) {
                return 0;
            }
            next[(int) kind] = now + MoveRules.LogEveryMs;
            int count = unlogged[(int) kind];
            unlogged[(int) kind] = 0;
            return count;
        }
    }
}

// Whether a fast move is only logged or also refused: the position is not passed on to the other players and the
// player is put back where the window started (PortalPacket.MoveByPortal).
public enum MoveCheckMode {
    LogOnly,
    Enforce,
}

public static class MoveCheckSetting {
    // Environment variable: "log" (or off, 0, false) only logs; "enforce", anything else, or unset refuses.
    public const string Option = "MS2_MOVE_CHECKS";

    // Set once from the environment; the tests set it for a handler test of the enforce path.
    public static MoveCheckMode Mode { get; internal set; } = Parse(Environment.GetEnvironmentVariable(Option));

    public static bool Enforce => Mode == MoveCheckMode.Enforce;

    public static MoveCheckMode Parse(string? value) {
        return value?.Trim().ToLowerInvariant() is "log" or "off" or "0" or "false" ? MoveCheckMode.LogOnly : MoveCheckMode.Enforce;
    }
}

// The positions a client synced within the last MoveRules.WindowMs. Locked: the server's own moves can come from
// another thread than the syncs.
public sealed class MoveWindow {
    // More than a client sends in the time a line stands still (one with each frame at the most): ticks that do not go on
    // keep no more, and the oldest is then the one measured from.
    private const int MaxSamples = 4096;

    private readonly object mutex = new();
    private int fast;

    internal int Count => samples.Count; // the positions kept, for the tests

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

    // The moves the server knows of, how far each moves the player and until when it counts. With no room left the shortest
    // one goes.
    private readonly (float Distance, long Until)[] knownMoves = new (float, long)[16];
    private long knownUntil = long.MinValue; // the last of them
    private float highestRate; // the highest way in a second within MoveRules.BoundHoldMs
    private long highestRateUntil = long.MinValue;
    // The silence before the positions that come now, and until when it counts (MoveRules.LateMs).
    private long gap;
    private long gapUntil = long.MinValue;
    private bool heard; // a position came, or the player's entry was told (Entered): silence counts from there
    private float gapRate; // the way in a second the budget got back for it
    private float highest; // the highest bound within MoveRules.BoundHoldMs
    private long highestUntil = long.MinValue;

    // A move the server knows of (a push of a hit it sent, the way of a skill it took). forMs: how long the move itself lasts.
    public void Allow(float distance, long now, long forMs = 0) {
        if (!(distance > 0) || !float.IsFinite(distance)) {
            return;
        }
        lock (mutex) {
            long until = now + Math.Max(0, forMs) + MoveRules.KnownMoveMs;
            int slot = 0;
            for (int i = 0; i < knownMoves.Length; i++) {
                if (now >= knownMoves[i].Until) {
                    slot = i;
                    break;
                }
                if (knownMoves[i].Distance < knownMoves[slot].Distance) {
                    slot = i;
                }
            }
            if (now >= knownMoves[slot].Until || knownMoves[slot].Distance < distance) {
                knownMoves[slot] = (distance, until);
            }
            knownUntil = Math.Max(knownUntil, until);
            budgetKnown = Math.Min(budgetKnown + distance, MoveRules.BudgetKnownMax);
        }
    }

    // The player came to the field: a line that stands still from here on is one of the silences.
    public void Entered(long now) {
        lock (mutex) {
            (heard, lastNow) = (true, now);
        }
    }

    // How old the positions that come now can be: the silence before them.
    public long LateBy(long now) {
        lock (mutex) {
            return Math.Max(!heard ? 0 : Math.Min(now - lastNow, MoveRules.LongestGapMs), now < gapUntil ? gap : 0);
        }
    }

    private float Known(long now) {
        float sum = 0;
        foreach ((float distance, long until) in knownMoves) {
            if (now < until) {
                sum += distance;
            }
        }
        return sum;
    }

    private int carrier; // the actor the player goes with, by its last position
    private long carriedAt = long.MinValue;

    // Whether the player already went with this actor: its first place there is measured like any other.
    public bool GoesWith(int actor, long now) {
        lock (mutex) {
            return actor != 0 && carrier == actor && now - carriedAt < MoveRules.OldPlaceMs;
        }
    }

    // A position the server can place without the client's word (next to the npc the player holds on to): the ones
    // after it are measured from there. The budget gets back a walk's way meanwhile.
    public void Carried(int tick, Vector3 position, long now, int actor = 0) {
        lock (mutex) {
            if (budget is { } left) {
                float walk = MoveRules.WalkPerSecond * Math.Clamp(now - budgetAt, 0, MoveRules.BudgetMs) / 1000f;
                budget = Math.Max(left, Math.Min(left + walk, MoveRules.WalkPerSecond * MoveRules.BudgetMs / 1000f));
                budgetAt = now;
            }
            carrier = actor;
            carriedAt = now;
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

    // The way still allowed (MoveRules.BudgetMs), null until the first position, and what moves the server knows of add.
    private float? budget;
    private float budgetKnown;
    private long budgetAt;

    // The place a long step (MoveRules.LongStep) to the last position Add took began at; null for any other.
    public Vector3? LongStepFrom { get; private set; }

    // Whether a move the server knows of still counts, or its own move of the player has not come back yet.
    public bool MovedByServer(long now) {
        lock (mutex) {
            return now < knownUntil || now < graceUntil || moved != null;
        }
    }

    // Whether the last position Add found too far was so by the budget and not by the window.
    public bool OverBudget { get; private set; }

    public float BudgetLeft {
        get {
            lock (mutex) {
                return (budget ?? 0) + budgetKnown;
            }
        }
    }

    // Takes the way from the last position out of the budget; false when it is not in it. An empty budget starts again
    // with a second's way, for the player put back.
    private bool Spend(float way, long now, float perSecond) {
        if (perSecond >= highestRate || now >= highestRateUntil) {
            highestRate = perSecond;
            highestRateUntil = now + MoveRules.BoundHoldMs;
        }
        float rate = highestRate;
        float most = rate * MoveRules.BudgetMs / 1000f + (now < gapUntil ? rate * gap / 1000f : 0);
        float left = budget is { } before ? before + rate * Math.Max(0, now - budgetAt) / 1000f : most;
        if (now < gapUntil) {
            // The first position of those a line brings at once is a walk's, the ones after it a glide's or a mount's.
            left += Math.Max(0, rate - gapRate) * gap / 1000f;
            gapRate = Math.Max(rate, gapRate == float.MaxValue ? 0 : gapRate);
        }
        left = Math.Min(left, most);
        budgetAt = now;
        left -= way;
        if (left < 0 && budgetKnown > 0) {
            float known = Math.Min(budgetKnown, -left);
            budgetKnown -= known;
            left += known;
        }
        budget = left < 0 ? perSecond : left;
        return left >= 0;
    }

    // The bound now: the caller's or the highest one of a moment ago, and what the moves the server knows of need beyond
    // the room it has for them.
    private float Bound(float maxDistance, long now) {
        if (maxDistance >= highest || now >= highestUntil) {
            highest = maxDistance;
            highestUntil = now + MoveRules.BoundHoldMs;
        }
        return now < knownUntil ? highest + Math.Max(0, Known(now) - MoveRules.KnownMoveRoom) : highest;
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

    // Whether the last position Add took is at neither place of a move by the server that has just been: it is no move of
    // the player's, and not one to pass on. Nothing is put back, as the server's move is on its way.
    public bool Elsewhere { get; private set; }

    // After a server move with a known place. False: the position is not measured, as it is still one from the old place
    // (held up on the line for up to MoveRules.OldPlaceMs) or within the grace time. True: it is measured from the new
    // place on, which is also where a player that went anywhere else is put back to.
    private bool Settles(int tick, Vector3 position, long now, float bound, float perSecond) {
        if (moved is not { } move) {
            return now >= graceUntil;
        }
        // The old place's positions are from before the move, a walk away at the most.
        float elapsed = Math.Max(0, now - move.Now) / 1000f;
        float walk = bound + (perSecond > 0 ? perSecond : bound) * elapsed;
        float toNew = MoveRules.Distance(move.To, position);
        float toOld = movedFrom is { } old ? MoveRules.Distance(old, position) : float.MaxValue;
        bool there = toNew <= toOld && toNew <= walk;
        bool late = toOld <= walk && now - move.Now < MoveRules.OldPlaceMs;
        if (!there && (now < graceUntil || late)) {
            Elsewhere = movedFrom != null && !late;
            return false;
        }
        moved = null;
        graceUntil = long.MinValue;
        samples.Clear();
        quiet = (tick, move.To, move.Now);
        return true;
    }

    // The check refused a position and puts the player back at back: the next position is measured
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

    // Takes a synced position. Returns the position of up to MoveRules.WindowMs before when this one is further
    // from it than MoveRules.MaxDistance, and starts again from this one then.
    // tick: the client's tick of the position. now: the server's clock. lag: the budget for positions that arrive
    // early; with none the client's ticks alone count. clockFast: the client's ticks run fast (ClockRate), so
    // nothing is drawn and the arrivals alone count.
    // perSecond: what the budget gets back in a second (MoveRules.FootPerSecond, a ride's); 0 leaves it out.
    // maxDistance: the bound for this window (a ride's is RideSpeed.MaxDistance), raised by Bound.
    public Vector3? Add(int tick, Vector3 position, long now, LagBudget? lag = null, bool clockFast = false, float maxDistance = MoveRules.MaxDistance, float perSecond = 0) {
        lock (mutex) {
            return AddLocked(tick, position, now, lag, clockFast, maxDistance, perSecond);
        }
    }

    // Whether Add would take the position as near enough, without taking it: for the early copy of a record
    // (ExtensionCommand.RemoteMotion), which is measured itself when it comes in its sync.
    public bool Near(Vector3 position, long now, float maxDistance = MoveRules.MaxDistance) {
        lock (mutex) {
            if (moved is { } move && movedFrom is { } old) {
                return !MoveRules.TooFar(move.To, position, maxDistance) || !MoveRules.TooFar(old, position, maxDistance);
            }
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

    private Vector3? AddLocked(int tick, Vector3 position, long now, LagBudget? lag, bool clockFast, float maxDistance, float perSecond) {
        float bound = Bound(maxDistance, now);
        if (heard && now - lastNow > MoveRules.WindowMs) {
            gap = Math.Min(now - lastNow, MoveRules.LongestGapMs);
            gapUntil = now + MoveRules.LateMs;
            gapRate = float.MaxValue;
        }
        heard = true;
        Elsewhere = false;
        Vector3? before = moved is { } placed ? placed.To : now >= graceUntil ? lastPosition : null;
        bool settled = moved == null;
        if (!Settles(tick, position, now, bound, perSecond)) {
            samples.Clear();
            quiet = null;
            lastTick = tick;
            lastNow = now;
            if (!Elsewhere) {
                lastPosition = position;
            }
            return null;
        }
        LongStepFrom = null;
        if (settled && before is { } stepFrom && now >= knownUntil && MoveRules.Distance(stepFrom, position) is var way and > MoveRules.LongStep
            && way > MoveRules.LongStepFactor * perSecond * Math.Max(0, unchecked(tick - lastTick)) / 1000f) {
            LongStepFrom = stepFrom;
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
        while (samples.Count > 0 && (samples.Count >= MaxSamples
                   || unchecked(tick - samples.Peek().Tick) > MoveRules.WindowMs && Leaves(samples.Peek().Now, now, lag, clockFast))) {
            (int Tick, Vector3 Position, long Now) left = samples.Dequeue();
            if (samples.Count == 0) {
                quiet = left;
            }
        }

        Vector3? from = null;
        if (samples.Count > 0) {
            // Positions held up for longer than the lag budget gives arrive within the window with ticks over a longer
            // time: the bound is that time's, as after a quiet time, but no more than the silence before them. Ticks set
            // ahead without one give nothing.
            long held = lag != null && now < gapUntil ? gap : 0;
            long span = clockFast ? held : Math.Min(unchecked(tick - samples.Peek().Tick), MoveRules.WindowMs + held);
            if (MoveRules.TooFar(samples.Peek().Position, position, bound * Math.Max(1f, span / (float) MoveRules.WindowMs))) {
                from = samples.Peek().Position;
            }
        } else if (quiet is { } last
                   && MoveRules.TooFar(last.Position, position, MoveRules.QuietMaxDistance(bound, now - last.Now, unchecked(tick - last.Tick), clockFast))) {
            from = last.Position;
        }
        quiet = null;
        OverBudget = false;
        if (from == null && perSecond > 0 && before is { } start && !Spend(MoveRules.Distance(start, position), now, perSecond)) {
            OverBudget = true;
            from = samples.Count > 0 ? samples.Peek().Position : start;
        }
        if (from != null) {
            samples.Clear();
            fast++;
        }
        samples.Enqueue((tick, position, now));
        return from;
    }
}

// How much a player's positions rise within MoveRules.WindowMs of the client's ticks.
public sealed class ClimbWatch {
    // More than a client sends in a second (one with each frame at the most): ticks that stand still keep no more.
    private const int MaxSamples = 512;

    private readonly Queue<(int Tick, float Height)> samples = new();
    private long nextLog = long.MinValue;
    private long nextStepLog = long.MinValue;

    // Whether a long step is logged now, once in MoveRules.LogEveryMs.
    public bool LogsStep(long now) {
        if (now < nextStepLog) {
            return false;
        }
        nextStepLog = now + MoveRules.LogEveryMs;
        return true;
    }

    // Something moves the player up, or it was moved: the next positions count from there.
    public void Clear() => samples.Clear();

    // Takes a height; the rise when it is more than MoveRules.ClimbHeight, once in MoveRules.LogEveryMs.
    public float? Add(int tick, float height, long now) {
        while (samples.Count > 0 && (samples.Count >= MaxSamples || unchecked((uint) (tick - samples.Peek().Tick)) > MoveRules.WindowMs)) {
            samples.Dequeue();
        }
        float lowest = height;
        foreach ((int _, float before) in samples) {
            lowest = Math.Min(lowest, before);
        }
        samples.Enqueue((tick, height));
        if (height - lowest <= MoveRules.ClimbHeight || now < nextLog) {
            return null;
        }
        nextLog = now + MoveRules.LogEveryMs;
        samples.Clear();
        return height - lowest;
    }
}
