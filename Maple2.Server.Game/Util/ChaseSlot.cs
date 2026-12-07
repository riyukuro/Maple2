using System.Numerics;

namespace Maple2.Server.Game.Util;

/// <summary>
/// Where a mob chasing a target walks to while other mobs stand or close in around the same target: a point on a ring
/// inside its reach, at the free angle nearest to the side the mob comes from, so a pack spreads around its target.
/// Before, every chaser walked to the target's own point and stopped where its path entered the reach, so mobs that
/// came from one side stood in one heap (nearest neighbour p10 3u among battle mobs near one player; on the original
/// server 27u KMS2, 10u GMS2). With nobody else near the target there is no slot and the mob walks to the target as before.
/// </summary>
public static class ChaseSlot {
    // The least distance kept between two mobs, and the body radius of a mob whose capsule has none.
    public const float MinSpacing = 30;
    public const float DefaultRadius = 25;
    // The first ring's radius as a part of the reach: the walk ends where it enters the reach, near its slot. A ring
    // holds slots one spacing apart down to half a spacing in radius (two slots across from each other).
    public const float RingFactor = 0.8f;
    public const int MaxRings = 3;
    // How near its slot a chaser counts as there.
    public const float Arrived = 10;
    // How far around the target (past its reach) another mob counts, and how far above or below.
    public const float NearMargin = 200;
    public const float NearHeight = 150;

    public readonly record struct Occupant(Vector2 Point, float Radius);

    public static float BodyRadius(float capsuleRadius) => capsuleRadius > 0 ? capsuleRadius : DefaultRadius;

    // Whether another mob at the point counts for the slots around the target.
    public static bool Near(Vector3 target, Vector3 point, float reach) {
        float near = reach + NearMargin;
        return MathF.Abs(point.Z - target.Z) <= NearHeight
            && Vector2.DistanceSquared(new Vector2(point.X, point.Y), new Vector2(target.X, target.Y)) <= near * near;
    }

    /// <summary>
    /// The slot for a mob at self with the body radius chasing a target to within reach, or null when there is no one
    /// else to keep apart from, no ring fits inside the reach, or no free slot is left (then the mob walks to the
    /// target). clip gives where a straight move over the navmesh from the target towards a slot ends (it stops at the
    /// first wall or ledge; null off the mesh): a slot is only taken when that move reaches it, so it is never behind
    /// a wall or past a ledge from the target, and it is inside the reach in 3D.
    /// </summary>
    public static Vector3? Find(Vector3 target, Vector3 self, float radius, float reach, IReadOnlyList<Occupant> occupants,
            Func<Vector3, Vector3, Vector3?> clip) {
        if (occupants.Count == 0 || !float.IsFinite(reach)) {
            return null;
        }

        float spacing = MathF.Max(MinSpacing, 2 * radius);
        float minRing = spacing / 2;
        float firstRing = reach * RingFactor;
        if (firstRing < minRing) {
            return null;
        }

        var center = new Vector2(target.X, target.Y);
        Vector2 from = new Vector2(self.X, self.Y) - center;
        float start = from.LengthSquared() > 1e-6f ? MathF.Atan2(from.Y, from.X) : 0;

        float ring = firstRing;
        for (int r = 0; r < MaxRings && ring >= minRing; r++, ring -= spacing) {
            // As many slots as fit a spacing apart by the chord between two neighbours (2 ring sin(pi/steps)).
            int steps = Math.Max(2, (int) (MathF.PI / MathF.Asin(Math.Clamp(spacing / (2 * ring), 0f, 1f))));
            float step = 2 * MathF.PI / steps;
            for (int k = 0; k <= steps / 2; k++) {
                // The first angle and, with an even count, the one across from it are tried once.
                for (int side = k == 0 || 2 * k == steps ? 1 : -1; side <= 1; side += 2) {
                    float angle = start + side * k * step;
                    Vector2 point = center + ring * new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                    if (!Free(point, radius, occupants)) {
                        continue;
                    }

                    Vector3? end = clip(target, new Vector3(point, target.Z));
                    if (end is not { } slot || !float.IsFinite(slot.X) || !float.IsFinite(slot.Y) || !float.IsFinite(slot.Z)) {
                        continue;
                    }
                    // Cut short by a wall or a ledge, out of reach above or below the target, or pulled in next to
                    // another mob by the cut: the next angle.
                    if (Vector2.Distance(new Vector2(slot.X, slot.Y), point) > spacing / 2
                        || (slot - target).LengthSquared() > reach * reach * 0.81f
                        || !Free(new Vector2(slot.X, slot.Y), radius, occupants)) {
                        continue;
                    }
                    return slot;
                }
            }
        }
        return null;
    }

    private static bool Free(Vector2 point, float radius, IReadOnlyList<Occupant> occupants) {
        for (int i = 0; i < occupants.Count; i++) {
            float keep = MathF.Max(MinSpacing, radius + occupants[i].Radius);
            if (Vector2.DistanceSquared(point, occupants[i].Point) < keep * keep) {
                return false;
            }
        }
        return true;
    }
}
