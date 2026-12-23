using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Game.Util;

// The skills on a field that push the players near them away, or pull them in, for as long as they run: the client moves its
// own player by the motion's push cylinder (WorldService::FUN_141bc8420, worldservice_1.cpp:5503) for each region skill and
// each npc in its cast, and no packet says so. Up to 1,800 units a second within 3,000 (50100902), five times a run.
// Read for each position of a player, changed seldom: the list is replaced, never written to.
public sealed class ForceZones {
    // How far a player's and an npc's places are apart from where the client has them.
    private const float Room = 1000f;

    private readonly record struct Zone(int ObjectId, IFieldEntity Source, Vector3[]? Points, float Speed, float Reach, long Until);

    private readonly object mutex = new();
    private volatile Zone[] zones = [];

    // points: where a region skill stands; none for a skill that goes with its source.
    public void Add(IFieldEntity source, SkillMetadataMotionProperty motion, long now, Vector3[]? points = null) {
        End(source.ObjectId, now);
        if (!(motion.PushSpeed > 0) || !(motion.PushReach > 0)) {
            return;
        }
        lock (mutex) {
            zones = [.. zones.Where(zone => now < zone.Until), new Zone(source.ObjectId, source, points, motion.PushSpeed, motion.PushReach, long.MaxValue)];
        }
    }

    // The skill is over. It counts on for the positions still on their way.
    public void End(int objectId, long now) {
        if (zones.Length == 0) {
            return;
        }
        lock (mutex) {
            zones = zones.Where(zone => now < zone.Until)
                .Select(zone => zone.ObjectId == objectId && zone.Until == long.MaxValue ? zone with { Until = now + MoveRules.LongestGapMs } : zone).ToArray();
        }
    }

    // How fast the skills around a place move a player there. since: from when the player's positions can be, as those of a
    // line that stood still are older.
    public float SpeedAt(Vector3 place, long since) {
        Zone[] now = zones;
        float runs = 0, ended = 0;
        foreach (Zone zone in now) {
            if (zone.Until == long.MaxValue) {
                runs += Reaches(zone, place) ? zone.Speed : 0;
            } else if (since < zone.Until - MoveRules.LongestGapMs + MoveRules.KnownMoveMs && zone.Speed > ended && Reaches(zone, place)) {
                ended = zone.Speed;
            }
        }
        return Math.Max(runs, ended);
    }

    private static bool Reaches(Zone zone, Vector3 place) {
        if (zone.Points == null) {
            return !MoveRules.TooFar(zone.Source.Position, place, zone.Reach + Room);
        }
        foreach (Vector3 point in zone.Points) {
            if (!MoveRules.TooFar(point, place, zone.Reach + Room)) {
                return true;
            }
        }
        return false;
    }
}
