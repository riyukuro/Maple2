using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Xml.Map;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// The whole list of wild pets (field pets of owner 0) by where the fork spawns them: for every map, every pet npc a
// region spawn row of a pet rate can bring (by the row's petspawninfo pairing, else by the pet of the npc's model that
// the client lists for the field) or a spawn point names. Needs MS2_DATA_FOLDER (with MS2_PLAYED_CLIENT_XML, LOCALE as
// the ingest takes them) and Resource/Exported.m2d; the tests call Assert.Ignore without them.
[NonParallelizable]
public class WildPetCensusDataTests {
    // One way a map brings a wild pet: the pet npc, the region row (or 0 for a spawn point) and the row's numbers.
    private record Source(int MapId, int PetNpcId, int PetId, string Path, int Row, int Population, int PetPopulation, int PetSpawnRate, bool Marked, int Markers = 0);

    // Every pet npc the retail client was seen adding as a field pet of no owner, per map (read from recorded play on both
    // the KMS and the GMS2 client). The fork has to bring each of these on that map.
    private static readonly Dictionary<int, int[]> RetailWildPets = new() {
        [2000014] = [61000002, 61000018, 61000084],
        [2000017] = [61000002, 61000018],
        [2000018] = [61000005],
        [2000041] = [61000002, 61000019, 61000047],
        [2000043] = [61000016, 61000029],
        [2000061] = [61000009],
        [2000083] = [61000019],
        [2000085] = [61000033],
        [2000086] = [61000077, 61000100],
        [2000092] = [61000018, 61000019, 61000047, 61000098],
        [2000110] = [61000077, 61000099],
        [2000114] = [61000007],
        [2000116] = [61000041],
        [2000117] = [61000026, 61000041, 61000096],
        [2000118] = [61000026, 61000097],
        [2000121] = [61000019],
        [2000148] = [61000046],
        [2000162] = [61000009],
        [2000260] = [61000067],
        [2000261] = [61000067],
        [2000263] = [61000067],
        [2000264] = [61000033],
        [2000411] = [61000033],
        [2000412] = [61000033],
        [2020001] = [61000159],
        [2020006] = [61000155, 61000157, 61000158],
        [2020008] = [61000167, 61000168],
        [2020009] = [61000163],
        [2020014] = [61000167],
        [2020016] = [61000156],
        [2020018] = [61000166],
        [2020029] = [61000153],
        [2020030] = [61000160],
        [2020031] = [61000154],
        [2020033] = [61000165, 61000170],
        [2020034] = [61000161],
        [2020037] = [61000169],
        [2020051] = [61000164],
        [63000002] = [61000059],
    };

    private static readonly List<string> MapStats = [];

    private static (List<Source> Sources, Dictionary<int, PetMetadata> Pets, Dictionary<int, IReadOnlyList<int>> Habitats, string Locale) Load() {
        MapStats.Clear();
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? census = MapXBlockCensus.Maps();
        if (census == null) {
            Assert.Ignore("MS2_DATA_FOLDER has no Resource/Exported.m2d");
        }
        (Dictionary<int, MapData> _, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        string xmlPath = Path.Combine(root!, "Xml.m2d");
        using var xml = new M2dReader(xmlPath);
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        Dictionary<int, NpcMetadata> npcs = MappedRows.Get("en", xmlPath, played == null ? null : playedPath,
            language => new NpcMapper(xml, language, played)).ToDictionary(npc => npc.Id);
        var petMapper = new PetMapper(xml);
        petMapper.Process();
        Dictionary<int, PetMetadata> pets = petMapper.Results.ToDictionary(pet => pet.Id);
        Dictionary<int, PetMetadata> petByNpc = petMapper.Results.GroupBy(pet => pet.NpcId).ToDictionary(group => group.Key, group => group.First());
        PackTables.Load(xml, locale);
        var tables = new TableMapper(xml, "en", played, null, locale);
        var meta = (FieldMetaTable) typeof(TableMapper).GetMethod("ParseFieldMetaTable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(tables, null)!;
        Dictionary<int, IReadOnlyList<int>> habitats = meta.FieldPets?.ToDictionary(entry => entry.Key, entry => entry.Value) ?? [];

        string? PetModel(int petId) =>
            pets.TryGetValue(petId, out PetMetadata? pet) && npcs.TryGetValue(pet.NpcId, out NpcMetadata? npc) ? npc.Model.Name : null;
        var mainTags = new Dictionary<string, List<NpcMetadata>>();
        var subTags = new Dictionary<string, List<NpcMetadata>>();
        foreach (NpcMetadata npc in npcs.Values) {
            foreach (string tag in npc.Basic.MainTags) (mainTags.TryGetValue(tag, out List<NpcMetadata>? list) ? list : mainTags[tag] = []).Add(npc);
            foreach (string tag in npc.Basic.SubTags) (subTags.TryGetValue(tag, out List<NpcMetadata>? list) ? list : subTags[tag] = []).Add(npc);
        }

        var sources = new List<Source>();
        foreach ((int mapId, MapMetadata map) in maps.OrderBy(entry => entry.Key)) {
            census!.TryGetValue(map.XBlock.ToLowerInvariant(), out MapXBlockCensus.Map? entities);
            IReadOnlyList<int>? fieldPets = habitats.GetValueOrDefault(mapId);
            if (map.Spawns.Any(row => row.PetSpawnRate > 0)) {
                MapStats.Add($"{mapId}\t{map.Spawns.Count}\t{map.Spawns.Sum(row => row.Population)}\t{map.Spawns.Count(row => row.PetSpawnRate > 0)}\t" +
                             $"{map.Spawns.Where(row => row.PetSpawnRate > 0).Sum(row => row.Population)}\t{entities?.PointNpcs.Count ?? 0}\t{entities?.Regions.Count ?? 0}");
            }
            foreach (MapMetadataSpawn row in map.Spawns.Where(row => row.PetSpawnRate > 0)) {
                int markers = entities?.Regions.Count(region => region.Id == row.Id) ?? 0;
                bool marked = markers > 0;
                // FieldManager.AddMobSpawn: the npcs of the row's tags that the client's rule keeps, each with its pet.
                var seen = new HashSet<int>();
                foreach (NpcMetadata npc in row.Tags.SelectMany(tag => mainTags.GetValueOrDefault(tag, []).Concat(subTags.GetValueOrDefault(tag, []))).Distinct()) {
                    if (RegionSpawnRules.Weight(npc.Basic, row.Tags, row.MinDifficulty, row.MaxDifficulty) is null) continue;
                    if (PetHabitatRules.PetOf(npc, row.PetIds, fieldPets, PetModel) is not { } petId || !pets.TryGetValue(petId, out PetMetadata? pet)) continue;
                    if (!seen.Add(pet.NpcId)) continue;
                    sources.Add(new Source(mapId, pet.NpcId, petId, row.PetIds.ContainsKey(npc.Id) ? "row" : "model", row.Id,
                        row.Population, row.PetPopulation, row.PetSpawnRate, marked, markers));
                }
            }
            if (entities != null) {
                foreach (int npcId in entities.PointNpcs.Distinct().Where(petByNpc.ContainsKey)) {
                    sources.Add(new Source(mapId, npcId, petByNpc[npcId].Id, "point", 0, 0, 0, 0, true));
                }
            }
        }
        return (sources, pets, habitats, locale);
    }

    [Test]
    public void WildPetCensus_ListsEveryMapThatBringsAWildPet() {
        (List<Source> sources, Dictionary<int, PetMetadata> pets, Dictionary<int, IReadOnlyList<int>> habitats, string locale) = Load();
        string? output = Environment.GetEnvironmentVariable("MS2_WILDPET_CENSUS_OUT");
        var lines = new List<string> { "map\tpetNpc\tpet\tpath\trow\tpopulation\tpetPopulation\tpetSpawnRate\tmarked\tmarkers" };
        lines.AddRange(sources.Select(s => $"{s.MapId}\t{s.PetNpcId}\t{s.PetId}\t{s.Path}\t{s.Row}\t{s.Population}\t{s.PetPopulation}\t{s.PetSpawnRate}\t{s.Marked}\t{s.Markers}"));
        if (!string.IsNullOrEmpty(output)) {
            System.IO.File.WriteAllLines(output + "." + locale + ".tsv", lines);
            System.IO.File.WriteAllLines(output + ".maps." + locale + ".tsv", MapStats.Prepend("map\trows\tpop\tpetRows\tpetPop\tpoints\tregions"));
        }
        // The reverse: a pet no map spawns and no field lists.
        var spawned = sources.Select(s => s.PetId).ToHashSet();
        if (!string.IsNullOrEmpty(output)) {
            System.IO.File.WriteAllLines(output + ".pets." + locale + ".tsv", pets.Values.OrderBy(pet => pet.Id).Select(pet =>
                $"{pet.Id}\t{pet.NpcId}\t{pet.Type}\t{pet.CollectGroup}\t{pet.Name}\t{string.Join(",", habitats.Where(entry => entry.Value.Contains(pet.Id)).Select(entry => entry.Key))}" +
                $"\t{string.Join(",", sources.Where(s => s.PetId == pet.Id).Select(s => s.MapId).Distinct())}"));
        }
        var neither = pets.Keys.Where(id => !spawned.Contains(id) && !habitats.Values.Any(list => list.Contains(id))).Order().ToList();
        TestContext.Out.WriteLine($"locale {locale}: {sources.Count} sources on {sources.Select(s => s.MapId).Distinct().Count()} maps, " +
                                  $"{spawned.Count} of {pets.Count} pets spawn, {neither.Count} neither spawn nor have a habitat: {string.Join(",", neither)}");
        Assert.That(sources, Is.Not.Empty);

        // Every pet npc retail showed on a map is brought by that map's rows or points.
        var missing = RetailWildPets.SelectMany(entry => entry.Value.Where(npcId => !sources.Any(s => s.MapId == entry.Key && s.PetNpcId == npcId))
            .Select(npcId => $"{entry.Key}:{npcId}")).ToList();
        Assert.That(missing, Is.Empty, "retail wild pets the fork does not spawn on that map");

        // Every pet a field lists as a habitat pet spawns on some map.
        var unspawned = habitats.Values.SelectMany(list => list).Distinct().Where(id => !spawned.Contains(id)).Order().ToList();
        Assert.That(unspawned, Is.Empty, "habitat pets no map spawns");

        // The pets nothing spawns are the event, cash and special collection groups, never a plain wild pet.
        var stray = pets.Values.Where(pet => !spawned.Contains(pet.Id) && pet.CollectGroup is not (900 or 100)).Select(pet => pet.Id).Order().ToList();
        Assert.That(stray, Is.Empty, "pets of a wild collection group that no map spawns");
    }
}
