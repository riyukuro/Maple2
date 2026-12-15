using Maple2.Database.Storage;
using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Util;

// The maps whose fields are made only for a dungeon room: each room's fields and its lobby (dungeonroom.xml
// fieldIDs and lobbyFieldID). A login on one whose room does not run goes to the return field.
public static class DungeonRoomMaps {
    public static IReadOnlySet<int> All(TableMetadataStorage? tableMetadata) {
        var maps = new HashSet<int>();
        if (tableMetadata == null) {
            return maps;
        }
        foreach (DungeonRoomMetadata room in tableMetadata.DungeonRoomTable.Entries.Values) {
            maps.UnionWith(room.FieldIds);
            if (room.LobbyFieldId != 0) {
                maps.Add(room.LobbyFieldId);
            }
        }
        return maps;
    }

    // The same with the fields of the random rooms (room_random.xml fieldIDs: the hat realms and shadow gates), made
    // only for their portal's room (FieldManager.UseRoomPortal). A login on one (the client closed, or the server
    // restarted, in the room) went to a plain open field of the realm's map, which saved the realm as the return field
    // and dropped the portal's spot: the realm could not be left. It now goes to the return field at that spot.
    public static IReadOnlySet<int> WithRandomRooms(TableMetadataStorage? tableMetadata, ServerTableMetadataStorage? serverTableMetadata) {
        var maps = new HashSet<int>(All(tableMetadata));
        if (serverTableMetadata == null) {
            return maps;
        }
        foreach (RandomRoomFieldMetadata room in serverTableMetadata.RoomRandomTable.Rooms.Values) {
            maps.UnionWith(room.FieldIds);
        }
        return maps;
    }
}
