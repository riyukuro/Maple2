using System.Numerics;

namespace Maple2.Server.Game.Util;

// When a splash sub-skill's region fires for the first time, in ms after the region is placed.
public static class SplashTiming {
    // immediateActive: at once, Delay is not used.
    // otherwise: Delay + Interval; the later fires follow every Interval.
    // onlySensingActive: the region looks for a target from the moment it is placed (SensingLife bounds how long).
    // The client only loads the flag (SkillActionSkill), so the server decides; in KMS2 and GMS2 packets a sensing
    // region fires on the first target to come near, well before its Delay or Interval: Med Kit 10600092
    // (interval 30000) after 1 s, Ice Cream Time 10300193 (interval 10000) at once, Mirror Image 10800162
    // (delay 10000) after 0.8 s.
    public static int FirstFire(bool immediateActive, bool onlySensingActive, int delay, int interval) {
        if (immediateActive || onlySensingActive) {
            return 0;
        }
        // A delay of 2147483647 with an interval passes the largest int, and such a region fires at once and then every
        // interval: in GMS2 packets 99999763 (interval 1000, 23 fires) from 46 to 108 ms after it is placed, all 23 of
        // them (6 regions).
        long wait = (long) delay + interval;
        return wait > int.MaxValue ? 0 : (int) wait;
    }

    // The step a region's fires run on in the official server, in ms: a row with interval 0 and several fires sends one
    // on each step. In GMS2 packets the 15 fires of 10500222 (delay 800, interval 0) go out from 844 to 2247 ms after
    // it is placed, 100.2 ms apart on average, and the 5 of 10500244 within 282 to 348 ms.
    public const int FireStep = 100;

    // The time between two fires of a splash region, in ms: its interval, up to the next whole step. In GMS2 packets
    // interval 75 fires every 101.5 ms (749 regions of 10900154), 150 every 197 (2,467 of 10900152 to 10900158) and
    // 250 every 297 to 300 (13), while 100, 200, 300, 400, 500 and 1000 keep their own time.
    public static int Spacing(int interval) => Math.Max(1, (interval + FireStep - 1) / FireStep) * FireStep;

    // How late a fire may come and still count as the server's own hitch, in ms. A region of a few fires then loses none
    // of them, the next follows one spacing after the late one: in GMS2 packets all 66 regions of 100 ms or less between
    // their fires that no caster's state ends sent every fire. Later than that the field was asleep. Chosen here.
    public const int HitchMs = 1000;

    // How long a region stands after its last fire, or after the npc that placed it left the field, in ms. In packets a
    // region is taken away about two steps after its last fire (KMS2: 2,433 regions, median 256 ms, 95% later than 204;
    // GMS2: 11,765, median 181), one with a removeDelay a step after that time (GMS2: 1000 after 1107 ms, 1500 after
    // 1619, 2000 after 2100). The client fades the region's effect out when it goes.
    public const int LingerMs = 2 * FireStep;

    public static long Linger(int removeDelay) => Math.Max(LingerMs, (long) removeDelay + FireStep);

    // Whether an immediateActive region's second fire comes with its first: its first one takes no interval, so with
    // interval 0 the next is due at once. In GMS2 packets the 5 fires of 10500244 go out at 0, 0, 100, 200 and 300 ms
    // (four regions, each with the first two at most 31 ms apart).
    public static bool SecondAtOnce(bool immediateActive, int interval, int fireCount) => immediateActive && interval == 0 && fireCount > 1;

    // When a region without a sensing look fires for the last time, in ms after it is placed.
    public static long LastFire(bool immediateActive, int delay, int interval, int fireCount) {
        int gaps = Math.Max(1, fireCount) - 1 - (SecondAtOnce(immediateActive, interval, fireCount) ? 1 : 0);
        return FirstFire(immediateActive, false, delay, interval) + (long) gaps * Spacing(interval);
    }

    // How long a sensing region (onlySensingActive) looks for a target, in ms after it is placed: its Delay, its
    // fires' Intervals and its RemoveDelay. Its rows give the time in Delay (a snare's 93000002, 30000) or in
    // Interval (Booby Trap 10600292, 20000: in GMS2 packets the region with no target is removed after 20.2 s),
    // and a row without fireCount fires once.
    public static long SensingLife(int delay, int interval, int removeDelay, int fireCount) {
        return delay + removeDelay + (long) Math.Max(1, fireCount) * interval;
    }

    // When a sensing region whose sensor has sensorForceInvokeByInterval fires though no one came, in ms after it is
    // placed: at its first interval (its Delay and one Interval), not before its sensor starts. Chosen here: the client
    // only loads the flag; in GMS2 packets a Booby Trap 10600292 (interval 20000) that reaches no one is removed at
    // 20.2 s, the 0.2 s after a fire a sensing region is removed at.
    public static long ForcedFire(int sensorStartDelay, int delay, int interval) => Math.Max(sensorStartDelay, (long) delay + interval);

    // Whether a region that fires only when made to (onlyManualActiveSplash) fires now: within its splashLifeTick and
    // splashInvokeCoolTick after its last fire. Chosen here: an invoke at the very tick the cool time or the life
    // ends still fires.
    public static bool CanInvoke(long now, long endTick, long nextInvokeTick) => now <= endTick && now >= nextInvokeTick;

    // What a fire of a region sends. The client plays the region's hit effect for every region damage packet,
    // before it reads the targets (CSceneStateGame::OnRegionSkillDamage), and KMS2 sends one for each fire: four
    // in five name no target, and no target packet goes before them. A cube skill's fire (the tile packet,
    // one for each target) is sent only when it reached someone, and KMS2 sends no target packet before it either.
    public static (bool Targets, bool Damage) FirePackets(bool cube, int targetCount) {
        return cube ? (false, targetCount > 0) : (false, true);
    }

    // The position a region damage packet gives with a target: KMS2 sends one of the region's own points there
    // (the points of its RegionSkill add packet), not the caster's position. Chosen here for a region of several
    // points: the one nearest the target. A region without points gives its own position.
    public static Vector3 FirePoint(IReadOnlyList<Vector3> points, Vector3 target, Vector3 region) {
        Vector3 best = region;
        float bestDistance = float.MaxValue;
        foreach (Vector3 point in points) {
            float distance = Vector3.DistanceSquared(point, target);
            if (distance < bestDistance) {
                best = point;
                bestDistance = distance;
            }
        }
        return best;
    }

    // The direction a region damage packet gives with a target: in KMS2 packets the unit vector from that point
    // to the target, in all three axes, and zero when the target stands on the point. A tile packet's direction
    // follows the same rule from its own point (TilePoint) in KMS2 packets.
    public static Vector3 FireDirection(Vector3 point, Vector3 target) {
        Vector3 offset = target - point;
        return offset == Vector3.Zero ? Vector3.Zero : Vector3.Normalize(offset);
    }

    // The point a tile packet gives for a cube skill: in KMS2 packets one block below the map's position of the
    // cube that holds the skill.
    public static Vector3 TilePoint(Vector3 cube) {
        return cube with { Z = cube.Z - BLOCK };
    }

    private const float BLOCK = 150f;
}
