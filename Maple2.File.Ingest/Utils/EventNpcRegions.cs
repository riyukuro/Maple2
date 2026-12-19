using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Utils;

/// <summary>
/// The SpawnNpc game events whose spawn point is no region spawn (MS2RegionSpawn) of their field. The field puts an
/// event npc at the region spawn the event names and skips one its map lacks (FieldManager, with a debug line only),
/// so such an npc never stands in the field. KR's 202103 CherryBlossom event names spawn point 96 on 02000088,
/// 02000111 and 02000115, and none of the three maps has a region spawn 96 (02000103's 96 is there), so the start and
/// complete npcs of quests 30000418 to 30000420 would never appear. The ingest lists such events of the table it
/// stores; it changes no row. An ended event is not stored (ParseGameEventTable), so those 202103 rows are listed
/// only when an overlay brings the event back.
/// </summary>
public static class EventNpcRegions {
    /// <param name="maps">Every map built: its id and xblock.</param>
    /// <param name="entities">The map entities of the xblocks.</param>
    /// <param name="serverTables">The server tables; the game event table among them.</param>
    /// <returns>One line per SpawnNpc event whose field or region spawn is missing, in event id order.</returns>
    public static List<string> Missing(IEnumerable<(int Id, string XBlock)> maps, IEnumerable<MapEntity> entities,
            IEnumerable<ServerTableMetadata> serverTables) {
        var xblocks = new Dictionary<int, string>();
        foreach ((int id, string xblock) in maps) {
            xblocks.TryAdd(id, xblock);
        }
        var regions = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (MapEntity entity in entities) {
            if (entity.Block is not Ms2RegionSpawn spawn) {
                continue;
            }
            if (!regions.TryGetValue(entity.XBlock, out HashSet<int>? ids)) {
                regions[entity.XBlock] = ids = [];
            }
            ids.Add(spawn.Id);
        }

        var missing = new List<string>();
        foreach (GameEventTable table in serverTables.Select(table => table.Table).OfType<GameEventTable>()) {
            foreach (GameEventMetadata gameEvent in table.Entries.Values.OrderBy(gameEvent => gameEvent.Id)) {
                if (gameEvent.Data is not SpawnNpcEvent npc) {
                    continue;
                }
                if (!xblocks.TryGetValue(npc.FieldId, out string? xblock)) {
                    missing.Add($"event {gameEvent.Id}: npc {npc.NpcId} at spawn point {npc.SpawnPointId} of {npc.FieldId}: no such map");
                } else if (!regions.TryGetValue(xblock, out HashSet<int>? ids) || !ids.Contains(npc.SpawnPointId)) {
                    missing.Add($"event {gameEvent.Id}: npc {npc.NpcId} at spawn point {npc.SpawnPointId} of {npc.FieldId}: the map has no region spawn {npc.SpawnPointId}");
                }
            }
        }
        return missing;
    }
}
