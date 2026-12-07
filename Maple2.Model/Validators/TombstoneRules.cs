using System.Numerics;
using Maple2.Model.Enum;

namespace Maple2.Model.Validators;

// Tombstone: i32 object id of the dead player, i32 hit count.
public static class TombstoneRules {
    // The client reports one hit per packet and never for the tombstone its own player owns.
    public static bool IsHit(int hits, int ownerObjectId, int hitterObjectId) {
        return hits == 1 && ownerObjectId != hitterObjectId;
    }

    // The client sends a hit only when its own skill's attack box meets the tombstone's box (WorldService,
    // worldservice_1.cpp:9330-9376), from a live player (a dead one casts nothing). Chosen here: the farthest such a hit
    // lands from the hitter, a long ranged skill plus the position lag; on the ground plane.
    public const float MaxHitRange = 1500f;

    public static bool InHitRange(Vector3 hitter, Vector3 tombstone, float slack) {
        return Vector2.Distance(new Vector2(hitter.X, hitter.Y), new Vector2(tombstone.X, tombstone.Y)) <= MaxHitRange + slack;
    }

    // The client sends one hit per attack tag that meets the box: a skill's tags come some frames apart. Chosen here:
    // at most HitsPerWindow hits from one hitter on one tombstone in HitWindowMs, which a run of fast skills stays under
    // and which stops a burst of packets breaking a tombstone at once.
    public const long HitWindowMs = 1000;
    public const int HitsPerWindow = 10;

    // Counts the hit in the hitter's window on the tombstone (its start tick and hits so far) when it is allowed.
    public static bool TakeHit(long tick, ref long windowStart, ref int hits) {
        if (tick - windowStart >= HitWindowMs || tick < windowStart) {
            windowStart = tick;
            hits = 0;
        }
        if (hits >= HitsPerWindow) {
            return false;
        }
        hits++;
        return true;
    }

    // A broken tombstone takes no more hits: a repeat packet must not count for hit_tombstone.
    public static bool CanHit(byte hitsRemaining) {
        return hitsRemaining > 0;
    }

    // Another player's hit takes a tombstone that still has hits left while its owner's revival is not blocked
    // (PC::IsRevivalBlocked, pc.cpp:2009, as for the pet below): not the dark tombstone (a death while the death penalty
    // runs) and not while a disableRevivalHere buff is on the owner. For a blocked owner the client shows no tombstone
    // bar (PC::FUN_141657730, pc.cpp:1625), and a break would revive in place, which that buff refuses.
    public static bool PlayerCanHit(byte hitsRemaining, DeathState state, bool revivalBuff) {
        return CanHit(hitsRemaining) && state != DeathState.Metal && !revivalBuff;
    }

    // timeResetDead when the constants have no row for it. Chosen here: the value of the KMS data.
    public const int DEFAULT_RESET_SECONDS = 180;

    // A row no later death can add to.
    public static bool RowExpired(long lastDeathMs, long nowMs, int resetSeconds) {
        return nowMs - lastDeathMs >= resetSeconds * 1000L;
    }

    // Deaths in a row: a death within timeResetDead seconds of the one before adds to the row, a later one
    // starts a new row. The time runs from death to death, a revive in between does not move it.
    public static int DeathStreak(int previousStreak, long previousDeathMs, long nowMs, int resetSeconds) {
        if (previousStreak <= 0) {
            return 1;
        }
        long gap = nowMs - previousDeathMs;
        return gap >= 0 && gap < resetSeconds * 1000L ? previousStreak + 1 : 1;
    }

    // hitPerDeadCount hits for each death in the row, at most maxDeadCount deaths counted.
    public static byte TotalHits(int deathStreak, int hitPerDeadCount, int maxDeadCount) {
        int deaths = Math.Clamp(deathStreak, 1, Math.Max(maxDeadCount, 1));
        return (byte) Math.Clamp(deaths * hitPerDeadCount, 0, byte.MaxValue);
    }

    public static byte AfterHit(byte hitsRemaining) {
        return hitsRemaining > 0 ? (byte) (hitsRemaining - 1) : (byte) 0;
    }

    // A summoned pet helps its dead owner up: the client's StateSummonRevive (statesummon.cpp:787) runs 3000 ms and
    // then, when the owner is dead and PC::IsRevivalBlocked (pc.cpp:2009) is false, sends Revival 3 with the pet's
    // object id. IsRevivalBlocked: a death count (RevivalConfirm), the dark tombstone or a buff with
    // disableRevivalHere; the first two are DeathState.Metal here.
    public const long PET_HIT_INTERVAL_MS = 3000;
    // Chosen here: how much ahead of the client's schedule (one hit per interval since the state entry) hits may run.
    public const long PET_HIT_SLACK_MS = 500;

    // The pet's revive state holds while its owner lies dead with a tombstone.
    public static bool PetHolds(bool ownerDead, bool hasTombstone) {
        return ownerDead && hasTombstone;
    }

    public static bool PetHelps(bool ownerDead, bool hasTombstone, DeathState state, bool revivalBuff) {
        return PetHolds(ownerDead, hasTombstone) && state != DeathState.Metal && !revivalBuff;
    }

    // The client's revive state sends Revival 3 each time its 3000 ms run out, the first 3000 ms after it enters the
    // state (which is after the server put the pet in it). Hits are paced against that schedule, not against the last
    // arrival: a late packet followed by one on time (network jitter) both count, and only more hits than the time
    // since the entry (plus the slack) allows are refused.
    public static bool PetHitDue(long tick, long enteredTick, long hitsTaken) {
        return hitsTaken < PetHitAllowance(tick, enteredTick);
    }

    // The hits the schedule allows by now: one per interval since the entry, the slack ahead.
    public static long PetHitAllowance(long tick, long enteredTick) {
        long elapsed = tick - enteredTick + PET_HIT_SLACK_MS;
        return elapsed >= 0 ? elapsed / PET_HIT_INTERVAL_MS : 0;
    }

    // Chosen here: how many unused hits of the schedule may be saved up (a late packet and one on time). Without a cap,
    // time the hits were refused (a disableRevivalHere buff) or not sent would let a client burst them all at once,
    // where the real client sends one per interval.
    public const int PET_HIT_BACKLOG = 2;

    // The hit count the next check runs against: hits the schedule allowed beyond the backlog count as spent.
    public static long PetHitsCounted(long tick, long enteredTick, long hitsTaken) {
        return Math.Max(hitsTaken, PetHitAllowance(tick, enteredTick) - PET_HIT_BACKLOG);
    }

    // The death penalty count makes the tombstone dark only while it runs: the client clears its count when the server
    // tick reaches the end tick (PC::FUN_141661ac0, from the PC update, pc.cpp:4470; an end tick of 0 is never cleared
    // there), and its death (PC::vfunc_137) darkens the tombstone only for a count above 0. The server's count stays
    // until the next field entry or penalty update, so the count alone would darken a tombstone the client does not.
    public static bool PenaltyRuns(int deathCount, long penaltyEndTick, long tick) {
        return deathCount > 0 && (penaltyEndTick == 0 || tick < penaltyEndTick);
    }
}
