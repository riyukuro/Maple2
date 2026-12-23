using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Game.Util;

// The channel change without a loading screen (ServerExtension.SeamlessChannel): the client keeps the map it has loaded.
// Chosen here, the original has none. Every no is the original's channel change, never a refusal of the change.
public static class SeamlessChannelRules {
    // How long a character has been in the field before it can leave it this way. The loading screen is what holds a
    // player who goes from channel to channel for a boss or a chest; without one this does.
    public const long MinFieldTime = 5000;

    // The server the player leaves: the client's loaded map is the character's, an open field with no room or owner.
    public static bool Leaves(int askedMapId, FieldManager? field, Vector3 position, long inFieldMs) {
        return inFieldMs >= MinFieldTime && Plain(askedMapId, field) && position != default;
    }

    // The server the player comes to: the entry is that map as an open field, on the very spot the move names.
    public static bool Arrives(int mapId, Vector3 spot, FieldManager? field, Vector3 position) {
        return Plain(mapId, field) && spot != default && position == spot;
    }

    private static bool Plain(int mapId, FieldManager? field) {
        return field != null && mapId != 0 && field.MapId == mapId && field.FieldType == FieldType.Default
               && field is not (HomeFieldManager or DungeonFieldManager)
               && (field.FieldInstance?.Type ?? InstanceType.none) == InstanceType.none;
    }
}
