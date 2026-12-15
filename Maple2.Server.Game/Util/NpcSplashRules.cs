using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Game.Util;

// Where an npc attack puts its region (splash) skills.
// The skill data marks a splash that needs no hit target (nonTargetActive). An attack that fires along a magic path
// (distance and velocity set) delivers such a splash where the path ends: KMS2 adds the region on the cell of the
// monster the shot was aimed at, about distance / velocity after the cast, far outside the attack's own range.
public static class NpcSplashRules {
    public enum Place {
        None, // no splash without a target
        Targets, // at the targets hit in the attack's range
        Landing, // where each magic path ends
    }

    public static bool NoTarget(SkillEffectMetadata effect) => effect.Splash is { NonTargetActive: true };

    public static bool Flies(MagicPath path) => path.Distance > 0 && path.Velocity > 0;

    public static Place Where(bool noTargetSplash, bool flies, int targetsInRange) {
        if (noTargetSplash && flies) {
            return Place.Landing;
        }
        if (targetsInRange > 0) {
            return Place.Targets;
        }
        return Place.None;
    }

    // A shot aimed at an actor lands on its cell.
    public static Vector3 LandPoint(Vector3 aimed) => aimed.Align();

    // A shot without an aim flies the path's distance along its direction (turned by the caster's facing when the
    // path rotates) and ends at the path's end offset height: chosen here.
    public static Vector3 EndPoint(Vector3 from, Vector3 rotation, MagicPath path) {
        Vector3 direction = path.Direction.LengthSquared() > 1e-6f ? Vector3.Normalize(path.Direction) : Vector3.UnitY;
        if (path.Rotate) {
            direction = direction.Rotate(rotation);
        }
        return (from + direction * path.Distance + new Vector3(0, 0, path.ControlEndOffsetValue.Z)).Align();
    }

    // The flight lasts the ground distance at the path's velocity.
    public static TimeSpan Flight(Vector3 from, Vector3 to, MagicPath path) {
        if (path.Velocity <= 0) {
            return TimeSpan.Zero;
        }
        float distance = new Vector2(to.X - from.X, to.Y - from.Y).Length();
        return TimeSpan.FromSeconds(distance / path.Velocity);
    }

    // Whether a shot along the path reaches the point: inside the path's distance on the ground.
    public static bool Reaches(Vector3 point, Vector3 from, MagicPath path) {
        return new Vector2(point.X - from.X, point.Y - from.Y).Length() <= path.Distance + AimSlack;
    }

    // The splash effects the hit targets still get once the shot's own regions are placed: the ones that need a
    // target. Without a landing every splash stays with the targets.
    public static IEnumerable<T> AtTargets<T>(IEnumerable<T> splashes, Func<T, bool> noTarget, bool landed) {
        return landed ? splashes.Where(effect => !noTarget(effect)) : splashes;
    }

    // The actors a shot can be aimed at: inside the path's distance on the ground, nearest first.
    public static IEnumerable<T> Aims<T>(IEnumerable<T> pool, Func<T, Vector3> position, Vector3 from, MagicPath path) {
        return pool
            .Select(actor => (Actor: actor, Distance: new Vector2(position(actor).X - from.X, position(actor).Y - from.Y).Length()))
            .Where(entry => Reaches(position(entry.Actor), from, path))
            .OrderBy(entry => entry.Distance)
            .Select(entry => entry.Actor);
    }

    // One block past the path's distance still counts: chosen here.
    public const float AimSlack = 150f;

    // The cells a region on a cube magic path (the attack's cubeMagicPathID) covers: one per path entry, at the entry's
    // fire offset from the point (turned by the caster's facing when the entry rotates), on the block grid unless the
    // entry ignores the adjust. The point's height is first put on the block grid. KMS2 sends Devorak's dark arrow
    // splash (99999956 on cube path 50000349) as the 8 cells of the path around the cell it lands on (KMS2 server,
    // build 2546: 31 regions of 8 cells, the cells exactly the path's offsets, unturned as the path does not rotate).
    // An entry with a fireFixed point starts there instead of at the point, as the client's magic does
    // (CMagic::FUN_1414609e0, magicdata.cpp:1411-1412): KR 50000580 (50100103's splash) fixes its four cells on the map.
    public static Vector3[] CubeCells(Vector3 point, IReadOnlyList<MagicPath> cube, Vector3 rotation) {
        Vector3 center = point.AlignHeight();
        var cells = new Vector3[cube.Count];
        for (int i = 0; i < cube.Count; i++) {
            MagicPath path = cube[i];
            Vector3 start = path.FireFixed != Vector3.Zero ? path.FireFixed : center;
            // Rotate(default) is not the identity (it turns by the half turn of the mirrored y axis), so an entry that
            // does not rotate takes its offset as it is, as KMS2 sends it.
            Vector3 position = start + (path.Rotate ? path.FireOffset.Rotate(rotation) : path.FireOffset);
            cells[i] = path.IgnoreAdjust ? position : position.Align();
        }
        return cells;
    }

    // Each cell of a cube region stands on the floor of its own column: the highest floor within CubeFloorReach above
    // or below the cell; a cell with no floor there is left out. On the same KMS2 server a cell sits up to 450 above
    // or 150 below the first, and regions near a ledge come with 7 or 4 cells. Across the KMS2 builds the npc regions
    // with more than one cell have their cells up to 600 above or below the first, so the reach is 600: chosen here.
    public static Vector3[] OnFloor(IReadOnlyList<Vector3> cells, Func<Vector3, float?> floorAt) {
        var placed = new List<Vector3>(cells.Count);
        foreach (Vector3 cell in cells) {
            if (floorAt(cell) is float floor) {
                placed.Add(cell with { Z = floor });
            }
        }
        return placed.ToArray();
    }

    public const float CubeFloorReach = 600f;
}
