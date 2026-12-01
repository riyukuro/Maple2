using System.Numerics;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// MS2SafeZone markers: standing points on the permanent floor of a map's play area. The client never reads them, so
// where one is used is the server's choice; both uses below only ever replace a point with one at least as close to
// the player as the point they replace.
public static class SafeZoneRules {
    // The nearest standing safe zone to the point, null when there is none. 'usable' lets the caller drop a zone that
    // is not on the navigation mesh. Ties keep the first marker, so the answer is stable.
    public static Ms2SafeZone? Nearest(IReadOnlyList<Ms2SafeZone>? zones, Vector3 from, Func<Vector3, bool>? usable = null) {
        if (zones == null) {
            return null;
        }
        Ms2SafeZone? best = null;
        float bestDistance = float.MaxValue;
        foreach (Ms2SafeZone zone in zones) {
            if (usable != null && !usable(zone.Position)) {
                continue;
            }
            float distance = Vector3.DistanceSquared(zone.Position, from);
            if (distance < bestDistance) {
                best = zone;
                bestDistance = distance;
            }
        }
        return best;
    }

    // The same-map revive point: the nearest usable safe zone to where the player died, but only when it is closer than
    // the nearest enabled player spawn (the revive picks a random spawn, which is never closer than that one), so the
    // player is never put farther away than before. Null keeps the spawn point revive.
    public static Ms2SafeZone? ReviveZone(IReadOnlyList<Ms2SafeZone>? zones, IEnumerable<Vector3> enabledSpawns, Vector3 death, Func<Vector3, bool>? usable = null) {
        Ms2SafeZone? zone = Nearest(zones, death, usable);
        if (zone == null) {
            return null;
        }
        float zoneDistance = Vector3.DistanceSquared(zone.Position, death);
        foreach (Vector3 spawn in enabledSpawns) {
            if (Vector3.DistanceSquared(spawn, death) <= zoneDistance) {
                return null;
            }
        }
        return zone;
    }

    // A fall return with no ground to go back to: the last ground position was never reported (still the zero point) or
    // the point above it cannot be stood on (outside the bounding box, off the navigation mesh), where the plain return
    // leaves the player at the zero point or does not move them at all. Only then is the nearest usable safe zone to
    // where the player is used; a usable last ground is kept as it is.
    public static Ms2SafeZone? FallReturnZone(IReadOnlyList<Ms2SafeZone>? zones, Vector3 lastGround, bool lastGroundUsable, Vector3 from, Func<Vector3, bool>? usable = null) {
        if (lastGround != Vector3.Zero && lastGroundUsable) {
            return null;
        }
        return Nearest(zones, from, usable);
    }
}
