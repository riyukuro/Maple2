using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// MS2_PLAYED_CLIENT_EXPORTED=<path>: the Resource/Exported.m2d of the client that is played (beside MS2_PLAYED_CLIENT_XML).
// The client loads a field's entities from ./Data/Resource/Exported/XBlock/<name>.xblock of its own pack, by the xblock
// name of its field table row (Unk_XBlockNameMap::LoadXBlock, client/ms2/unit_141859130.cpp). With the option set, the
// map entities (npc spawn points, portals, interact objects, ...), the map data and the navmesh are read from that pack
// instead of the data folder's, so the server places what the played client draws. Unset, the ingest is unchanged.
public static class PlayedXBlocks {
    public const string Option = "MS2_PLAYED_CLIENT_EXPORTED";

    // The played client's Exported pack; null when the option is unset or blank.
    public static string? Path(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // The Exported pack the entities are read from: the played client's when set, else the data folder's.
    public static string ExportedPath(string dataExportedPath, string? playedExportedPath) => playedExportedPath ?? dataExportedPath;

    public sealed record KindCount(int Added, int Removed, int Changed);

    public sealed record Census(
        int Same,
        int Differ,
        int DifferUnmapped,
        int PlayedOnly,
        int PackOnly,
        IReadOnlyDictionary<string, KindCount> Kinds,
        IReadOnlyList<string> Examples,
        IReadOnlyList<string> LostSpawnIds);

    // Compares the xblocks the maps name between the data folder's Exported pack and the played client's: same bytes,
    // different bytes, different bytes with the same mapped entities (props the server maps nowhere, such as the navmesh
    // PhysX whiteboxes, or a new save order), and the xblocks only one pack has. Per entity kind (the MapEntity block type):
    // the entities only the played pack has (added), only the data pack has (removed) and those whose block differs
    // (changed). LostSpawnIds: the ids of an xblock that the played pack no longer has (SpawnIds: npc, pc and event spawn
    // points and region spawns, which the map spawn tags and the server's combine spawn tables name; interact objects
    // and breakables, which the triggers name).
    // packParser and playedParser read pack and played.
    public static Census Diff(M2dReader pack, XBlockParser packParser, M2dReader played, XBlockParser playedParser, IEnumerable<string> usedXBlocks) {
        Dictionary<string, PackFileEntry> packFiles = XBlockFiles(pack);
        Dictionary<string, PackFileEntry> playedFiles = XBlockFiles(played);
        var packMapper = new MapEntityMapper(packParser);
        var playedMapper = new MapEntityMapper(playedParser);

        int same = 0, differ = 0, differUnmapped = 0, playedOnly = 0, packOnly = 0;
        var kinds = new SortedDictionary<string, KindCount>(StringComparer.Ordinal);
        var examples = new List<string>();
        var lost = new List<string>();
        foreach (string xblock in usedXBlocks.Where(name => name.Length > 0).Distinct().Order(StringComparer.Ordinal)) {
            bool inPack = packFiles.TryGetValue(xblock, out PackFileEntry? packFile);
            bool inPlayed = playedFiles.TryGetValue(xblock, out PackFileEntry? playedFile);
            if (!inPack || !inPlayed) {
                playedOnly += inPlayed && !inPack ? 1 : 0;
                packOnly += inPack && !inPlayed ? 1 : 0;
                continue;
            }
            if (pack.GetBytes(packFile!).AsSpan().SequenceEqual(played.GetBytes(playedFile!))) {
                same++;
                continue;
            }
            Dictionary<Guid, MapEntity> before = Entities(packParser, packMapper, xblock);
            Dictionary<Guid, MapEntity> after = Entities(playedParser, playedMapper, xblock);
            bool changed = false;
            foreach (Guid guid in before.Keys.Union(after.Keys).Order()) {
                bool had = before.TryGetValue(guid, out MapEntity? old);
                bool has = after.TryGetValue(guid, out MapEntity? now);
                string kind = (now ?? old)!.Block.GetType().Name;
                KindCount count = kinds.GetValueOrDefault(kind, new KindCount(0, 0, 0));
                string? change = null;
                if (!had) {
                    count = count with { Added = count.Added + 1 };
                    change = "added";
                } else if (!has) {
                    count = count with { Removed = count.Removed + 1 };
                    change = "removed";
                } else if (old!.Name != now!.Name || BlockJson(old.Block) != BlockJson(now.Block)) {
                    count = count with { Changed = count.Changed + 1 };
                    change = "changed";
                }
                if (change == null) {
                    continue;
                }
                kinds[kind] = count;
                changed = true;
                if (examples.Count < 12) {
                    examples.Add($"{xblock} {kind} {(now ?? old)!.Name} {change}");
                }
            }
            HashSet<int> playedIds = after.Values.SelectMany(entity => SpawnIds(entity.Block)).ToHashSet();
            foreach (int id in before.Values.SelectMany(entity => SpawnIds(entity.Block)).Distinct().Order()) {
                if (!playedIds.Contains(id)) {
                    lost.Add($"{xblock} {id}");
                }
            }
            if (changed) {
                differ++;
            } else {
                differUnmapped++;
            }
        }
        return new Census(same, differ, differUnmapped, playedOnly, packOnly, kinds, examples, lost);
    }

    public static void Report(Census census) {
        Console.WriteLine($"{Option}: map xblocks the same in both packs: {census.Same}; with other entities in the played pack: {census.Differ}; "
                          + $"other bytes, same mapped entities: {census.DifferUnmapped}; only in the played pack: {census.PlayedOnly}; only in the data pack: {census.PackOnly}");
        foreach ((string kind, KindCount count) in census.Kinds) {
            Console.WriteLine($"  {kind}: {count.Added} added, {count.Removed} removed, {count.Changed} changed (read from the played pack)");
        }
        foreach (string example in census.Examples) {
            Console.WriteLine($"  e.g. {example}");
        }
        Console.WriteLine($"{Option}: spawn point ids the played pack no longer has: {census.LostSpawnIds.Count}{(census.LostSpawnIds.Count == 0 ? "" : " (" + string.Join(", ", census.LostSpawnIds.Take(12)) + ")")}");
    }

    // The id an entity carries that other data names: the spawn point id of an npc, pc or event spawn point, the id of a
    // region spawn, the interact id of an interact object and the id of a breakable; none for other blocks or id 0.
    internal static IEnumerable<int> SpawnIds(MapBlock block) {
        int id = block switch {
            Ms2RegionSpawn region => region.Id,
            SpawnPoint spawn => spawn.SpawnPointId,
            InteractObject interact => interact.InteractId,
            Breakable breakable => breakable.Id,
            BreakableActor actor => actor.Id,
            _ => 0,
        };
        return id != 0 ? [id] : [];
    }

    internal static Dictionary<Guid, MapEntity> Entities(XBlockParser parser, MapEntityMapper mapper, string xblock) {
        var entities = new Dictionary<Guid, MapEntity>();
        parser.ParseMap(xblock, list => {
            foreach (MapEntity entity in mapper.ParseMap(xblock, list)) {
                entities[entity.Guid] = entity;
            }
        });
        return entities;
    }

    private static string BlockJson(MapBlock block) => JsonSerializer.Serialize(block, PropertyBuilderExtensions.Options);

    // The xblock files of a pack by lower-case name (xblock/<name>.xblock).
    private static Dictionary<string, PackFileEntry> XBlockFiles(M2dReader reader) {
        var files = new Dictionary<string, PackFileEntry>(StringComparer.Ordinal);
        foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("xblock/"))) {
            files.TryAdd(System.IO.Path.GetFileNameWithoutExtension(file.Name).ToLower(), file);
        }
        return files;
    }
}
