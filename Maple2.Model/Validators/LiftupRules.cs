using System.Numerics;
using Maple2.Model.Common;

namespace Maple2.Model.Validators;

// Weapon cubes of a field (rocks, signs and the like a player lifts). A lifted cube is away until its respawn
// time; the client hides it until the tick it is given (ResponseCube 17 and 27).
public static class LiftupRules {
    public static bool IsAway(long until, long now) {
        return until > now;
    }

    // The client compares against its own 32-bit tick count.
    public static int ClientTick(long tick) {
        return unchecked((int) tick);
    }

    // PullObjectWeaponAction (FUN_140959eb0): the client offers a lift only for a weapon cube within the cube's
    // ObjectWeaponActiveDistance of the player (150 for a cube without one). The server knows the position of the
    // player's last move packet, so it refuses a lift only past that distance plus one cell.
    public const float DefaultActiveDistance = 150f;
    public const float ReachSlack = 150f;

    public static bool InReach(Vector3 cube, Vector3 player, float activeDistance) {
        float reach = activeDistance > 0 ? activeDistance : DefaultActiveDistance;
        return Vector3.Distance(cube, player) <= reach + ReachSlack;
    }

    // A weapon cube's npcs (ObjectWeaponSpawnNpcCount of ObjectWeaponSpawnNpcCode, rolled at ObjectWeaponSpawnNpcRate
    // on a lift) leave the field after ObjectWeaponSpawnNpcLifeTick milliseconds; 0 keeps them.
    public static TimeSpan SpawnLife(int lifeTick) {
        return lifeTick > 0 ? TimeSpan.FromMilliseconds(lifeTick) : TimeSpan.Zero;
    }

    // The cubes still away, with the tick each comes back at.
    public static List<(Vector3B Position, int RespawnTick)> Away(IEnumerable<KeyValuePair<Vector3B, long>> lifted, long now) {
        var result = new List<(Vector3B, int)>();
        foreach ((Vector3B position, long until) in lifted) {
            if (IsAway(until, now)) {
                result.Add((position, ClientTick(until)));
            }
        }
        return result;
    }
}
