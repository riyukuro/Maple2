using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// Breakable: the entity id, i64 skill uid, i32 skill id, i16 level, u8 motion point, u8 attack point.
public static class BreakableRules {
    // A broken breakable gives nothing again until the server shows it once more: a repeat of the hit packet
    // must not drop or count a second time. Any other state breaks: a box a trigger makes visible keeps the
    // Hide state it was built with.
    public static bool CanBreak(BreakableState state) {
        return state != BreakableState.Break;
    }

    // The hit comes from a tag of one of the player's casts (castKnown), with the cast's skill id and level
    // (sameSkill), after the cast's attack point packets declared at least one tag (pointAttacks).
    public static bool FromCast(bool castKnown, bool sameSkill, int pointAttacks) {
        return castKnown && sameSkill && pointAttacks > 0;
    }

    // The client registers a breakable area only for an attack whose brokenOffence is not 0
    // (WorldService::FUN_141bc3470, worldservice_1.cpp:4206), so no hit comes from any other attack point, and a
    // motion or attack point the skill level does not have is refused. A skill level the server's data lacks (null)
    // is not refused: the client may have it (the KR client has 834 breaking attacks in 357 skill levels the server
    // pack lacks, which a played-client ingest adds; none is missing inside a level the pack has), and the server
    // cannot tell.
    public static bool? AttackBreaks(SkillMetadata? skill, byte motionPoint, byte attackPoint) {
        if (skill == null) {
            return null;
        }
        if (motionPoint >= skill.Data.Motions.Length) {
            return false;
        }
        SkillMetadataAttack[] attacks = skill.Data.Motions[motionPoint].Attacks;
        return attackPoint < attacks.Length && attacks[attackPoint].BrokenOffence != 0;
    }
}

// The move cycle clock of a moving breakable as the client runs it (CBreakableObject::Update,
// breakableobject.cpp:382-392): nTime = server tick + the entity's moveTimeOffset + the packet's added time
// (m_nSyncB), all unsigned 32-bit; position = nTime % cycle. A stopped one (m_nSyncA 0) goes on moving until nTime
// passes the packet's stop point (m_nSyncC) and then holds m_nSyncC % cycle.
public static class BreakableCycle {
    public static int Clock(int serverTick, int moveTimeOffset, int addedTime) => unchecked(serverTick + moveTimeOffset + addedTime);

    // Seconds of the entity's data to the client's ms: FUN_14028d260 (commonutil.cpp:610) truncates the float product,
    // and the cycle code takes it as a 32-bit int.
    public static int Ms(float seconds) => unchecked((int) (long) (seconds * 1000f));

    // The cycle length in ms (breakableobject.cpp:383-389): the start wait, the move, the end wait and the move back,
    // summed unsigned 32-bit as the client does (some waits run past 2^32 ms); moveRoundType 1 ends it at the end wait.
    // 0: the entity does not move (no moveDuration).
    public static uint Length(float moveDuration, float waitStart, float waitEnd, int roundType) {
        if (moveDuration <= 0) {
            return 0;
        }
        unchecked {
            uint wait1 = (uint) Ms(waitStart) + (uint) Ms(moveDuration) + (uint) Ms(waitEnd);
            return roundType == 1 ? wait1 : wait1 + (uint) Ms(moveDuration);
        }
    }

    // A start (set_breakable 1) of a platform that has come back to its base (the clock is past the stop point, as the
    // client checks it, breakableobject.cpp:391) restarts the cycle at its beginning: the added time puts the server
    // tick plus the added time at a multiple of the cycle now, so the platform waits its start wait at its base and then
    // makes a full move. The entity's moveTimeOffset stays on top of that, as the client adds it to every clock
    // (breakableobject.cpp:382; only the entity's data sets it, :597): platforms the map staggers by their offsets
    // start staggered. A start before it got there keeps the added time, so the round it is on goes on. Without a
    // cycle (no cycle data) every start puts the clock at the offset.
    // KMS2 and GMS2 (the platforms the triggers start, all with no offset): 966 starts after the stop point gave a
    // clock within 400 ms (the packet's travel) of a multiple of the cycle, such as 02000312's lift pulls with added
    // times 1713, 8089 and 2404 on its 9000 ms cycle; the 19 starts before it kept the added time.
    public static int Start(int serverTick, int moveTimeOffset, int addedTime, int stopPoint, uint cycle) {
        uint clock = unchecked((uint) Clock(serverTick, moveTimeOffset, addedTime));
        if (cycle != 0 && clock <= unchecked((uint) stopPoint)) {
            return addedTime;
        }
        uint bare = unchecked((uint) Clock(serverTick, 0, 0));
        if (cycle == 0) {
            return unchecked((int) (0 - bare));
        }
        return unchecked((int) ((cycle - bare % cycle) % cycle));
    }

    // A stop (set_breakable 0) lets the platform end its round: the stop point is the next clock at which the cycle is
    // at the end of its start wait, so it comes back to its base and holds there. KMS2 and GMS2: all 1,509 stop points
    // are at an end of the start wait, such as 02000312's 122122000, 122167000 and 122176000 (each 1000, the start
    // wait, past a multiple of 9000). Of the 664 whose round the clock can tell (the 845 on 81000002_item have cycles
    // of 200 to 300 ms, under the packet's travel time), 658 are at the next one and 6 (one stop of six platforms on
    // 52000120, 107 ms before the end of the way back on an 8000 ms cycle) came a cycle later, which fits a
    // look-ahead between 1.1 and 1.8 s or an extra round for a stop on the way back; neither is followed here. A stop
    // inside the start wait holds at once (no retail stop there is known).
    // Without a cycle it holds where it is now.
    public static int Stop(int clock, uint cycle, int waitStart) {
        if (cycle == 0) {
            return clock;
        }
        unchecked {
            uint now = (uint) clock;
            uint pos = now % cycle;
            uint wait0 = (uint) waitStart;
            return (int) (now - pos + wait0 + (pos > wait0 ? cycle : 0));
        }
    }
}
