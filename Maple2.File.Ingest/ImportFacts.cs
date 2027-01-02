using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using Maple2.Database.Context;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Common;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.File.Ingest;

// What the mappers take from the tables imported before them. The item and npc mappers leave theirs in memory; when a
// part import does not run them, it is read back from their tables.
public sealed class ImportFacts {
    private readonly MetadataContext context;
    private List<MapMetadata>? maps;
    private List<MapEntity>? spawns;

    // The items' ranks and jumping levels, and that they are there at all (shops, gifts, the burning event).
    public readonly ImportFact Item;
    // The skills the items give.
    public readonly ImportFact ItemSkill;
    // What a server pack changed of the played client's skills: found by a comparison that no mapper's reads show.
    public readonly ImportFact PackSkills;
    // The same of the data folder's items.
    public readonly ImportFact PackItems;
    // The npcs that are there (spawn points).
    public readonly ImportFact Npc;
    // The xblocks of the maps.
    public readonly ImportFact MapXBlock;
    // The quests' rule over maps, spawn points and scripts; only with a played client.
    public readonly ImportFact? QuestGuard;
    public QuestMapper.PlayedClientGuard? Guard { get; private set; }

    public ImportFacts(MetadataContext context, bool playedClient, PackSkills? packSkills, PackItemChanges? packItems) {
        this.context = context;
        bool itemsLoaded = false;
        Item = new ImportFact("item", ["item"], () => Lines(ItemMapper.ItemFactsById.OrderBy(item => item.Key)
            .Select(item => $"{item.Key} {item.Value.NotInPlayedClient} {item.Value.Rank} {item.Value.JumpingTargetLevel}")), LoadItems);
        ItemSkill = new ImportFact("item-skill", ["item"], () => Lines(ItemMapper.ItemFactsById.Values
            .Select(item => item.Skill is { } skill ? $"{skill.Id} {skill.WeaponId}" : "-").Distinct().Order(StringComparer.Ordinal)), LoadItems);
        PackSkills = new ImportFact("pack-skills", [], () => packSkills == null ? 0 : Lines(packSkills.Laid()));
        PackItems = new ImportFact("pack-items", [], () => packItems == null ? 0 : Lines(packItems.Lines()));
        Npc = new ImportFact("npc", ["npc"], () => Lines(NpcMapper.NpcIds.Order().Select(id => id.ToString())), () => {
            NpcMapper.NpcIds.Clear();
            NpcMapper.NpcIds.UnionWith(context.NpcMetadata.AsNoTracking().Select(npc => npc.Id));
        });
        MapXBlock = new ImportFact("map", ["map"], () => Lines(context.MapMetadata.AsNoTracking().OrderBy(map => map.Id)
            .Select(map => new { map.Id, map.XBlock }).AsEnumerable().Select(map => $"{map.Id} {map.XBlock}")));
        if (playedClient) {
            QuestGuard = new ImportFact("quest-guard", ["map", "map-entity", "server-table"], () => {
                Guard = QuestMapper.PlayedClientGuard.From(Maps.Select(map => (map.Id, map.XBlock, map.Property.NotInPlayedClient)), Spawns,
                    context.ServerTableMetadata.AsNoTracking().Where(table => table.Name == ServerTableNames.SCRIPT_FUNCTION).AsEnumerable());
                return Lines(Sets(Guard.NpcMaps).Concat(Sets(Guard.MoveMaps)).Append(string.Join(' ', Maps.Select(map => map.Id).Where(id => !Guard.Lacks(id)).Order())));
            });
        }
        return;

        void LoadItems() {
            if (itemsLoaded) {
                return;
            }
            itemsLoaded = true;
            ItemMapper.ItemFactsById.Clear();
            foreach (ItemMetadata item in context.ItemMetadata.AsNoTracking()) {
                ItemMapper.ItemFactsById[item.Id] = ItemFacts.Of(item);
            }
        }
    }

    private List<MapMetadata> Maps => maps ??= context.MapMetadata.AsNoTracking().OrderBy(map => map.Id).ToList();

    // The spawn points and region spawns alone: the table has over 260,000 rows.
    private List<MapEntity> Spawns => spawns ??= context.MapEntity
        .FromSqlRaw($"SELECT * FROM `map-entity` WHERE JSON_EXTRACT(Block, '$.\"!\"') IN ({string.Join(", ", SpawnKinds)})").AsNoTracking().ToList();

    private static IEnumerable<int> SpawnKinds => typeof(MapBlock).GetCustomAttributes<JsonDerivedTypeAttribute>()
        .Where(kind => kind.DerivedType.IsAssignableTo(typeof(SpawnPointNPC)) || kind.DerivedType == typeof(Ms2RegionSpawn))
        .Select(kind => (int) kind.TypeDiscriminator!);

    // The SpawnNpc game events whose region spawn their field lacks (EventNpcRegions).
    public List<string> EventNpcGaps() => EventNpcRegions.Missing(Maps.Select(map => (map.Id, map.XBlock)), Spawns,
        context.ServerTableMetadata.AsNoTracking().Where(table => table.Name == ServerTableNames.GAME_EVENT).AsEnumerable());

    // The entities are many; nothing after the quests reads them.
    public void Forget() {
        spawns = null;
        maps = null;
    }

    private static IEnumerable<string> Sets(IReadOnlyDictionary<int, HashSet<int>> sets) =>
        sets.OrderBy(entry => entry.Key).Select(entry => $"{entry.Key}: {string.Join(' ', entry.Value.Order())}").Append("--");

    private static uint Lines(IEnumerable<string> lines) => PackReads.Crc(string.Join('\n', lines));
}
