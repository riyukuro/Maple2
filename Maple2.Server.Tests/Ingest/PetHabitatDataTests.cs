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
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Map;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// Every pet the client lists as living in a field (fieldmetadata.xml <pet id><field id/></pet>, the Pet Album's
// habitats) on a field with a region spawn of a pet rate: some region spawn of that field brings it on its pet roll
// (PetHabitatRules, as FieldManager.AddMobSpawn picks the row's npcs). Before, only petspawninfo.xml rows did, and 19
// habitats had none: 63000056's slime 61000002 (the pet guide's hungry slime) and 18 Kritias pets on 2020001 to
// 2020051. Needs MS2_DATA_FOLDER (with MS2_PLAYED_CLIENT_XML, LOCALE and MS2_FEATURE_ENV as the ingest takes them);
// the test calls Assert.Ignore without it.
[NonParallelizable]
public class PetHabitatDataTests {
    [Test]
    public void EveryHabitatOnAPetRateField_HasARegionNpcThatBringsIt() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        (Dictionary<int, MapData> _, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        string xmlPath = Path.Combine(root!, "Xml.m2d");
        using var xml = new M2dReader(xmlPath);
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        Dictionary<int, NpcMetadata> npcs = MappedRows.Get("en", xmlPath, played == null ? null : playedPath,
            language => new NpcMapper(xml, language, played)).ToDictionary(npc => npc.Id);
        var pets = new PetMapper(xml);
        pets.Process();
        Dictionary<int, PetMetadata> petRows = pets.Results.ToDictionary(pet => pet.Id);
        PackTables.Load(xml, locale);
        var tables = new TableMapper(xml, "en", played, null, locale);
        var meta = (FieldMetaTable) typeof(TableMapper).GetMethod("ParseFieldMetaTable", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(tables, null)!;
        Assert.That(meta.FieldPets, Is.Not.Null.And.Not.Empty);
        Assert.That(meta.FieldPets!.GetValueOrDefault(63000056), Does.Contain(61000002), "fieldmetadata lists the slime pet on 63000056");

        string? PetModel(int petId) =>
            petRows.TryGetValue(petId, out PetMetadata? pet) && npcs.TryGetValue(pet.NpcId, out NpcMetadata? npc) ? npc.Model.Name : null;
        var mainTags = new Dictionary<string, List<NpcMetadata>>();
        var subTags = new Dictionary<string, List<NpcMetadata>>();
        foreach (NpcMetadata npc in npcs.Values) {
            foreach (string tag in npc.Basic.MainTags) (mainTags.TryGetValue(tag, out List<NpcMetadata>? list) ? list : mainTags[tag] = []).Add(npc);
            foreach (string tag in npc.Basic.SubTags) (subTags.TryGetValue(tag, out List<NpcMetadata>? list) ? list : subTags[tag] = []).Add(npc);
        }

        int habitats = 0, byRow = 0, byModel = 0, extraPairs = 0;
        var unbound = new List<string>();
        var extraFields = new HashSet<int>();
        var byModelFields = new HashSet<int>();
        foreach ((int fieldId, IReadOnlyList<int> fieldPets) in meta.FieldPets.OrderBy(entry => entry.Key)) {
            if (!maps.TryGetValue(fieldId, out MapMetadata? map) || map.Spawns.All(row => row.PetSpawnRate <= 0)) {
                continue;
            }
            // The pets the field's pet-rate rows bring, each from the npcs the row's tags keep (FieldManager.AddMobSpawn).
            var rowPets = new HashSet<int>();
            var brought = new HashSet<int>();
            foreach (MapMetadataSpawn row in map.Spawns.Where(row => row.PetSpawnRate > 0 && row.Population > 0)) {
                IEnumerable<NpcMetadata> tagged = row.Tags.SelectMany(tag =>
                    mainTags.GetValueOrDefault(tag, []).Concat(subTags.GetValueOrDefault(tag, []))).Distinct();
                foreach (NpcMetadata npc in tagged) {
                    if (RegionSpawnRules.Weight(npc.Basic, row.Tags, row.MinDifficulty, row.MaxDifficulty) is null) continue;
                    if (row.PetIds.TryGetValue(npc.Id, out int rowPet)) rowPets.Add(rowPet);
                    if (PetHabitatRules.PetOf(npc, row.PetIds, fieldPets, PetModel) is not { } pet) continue;
                    brought.Add(pet);
                    if (!row.PetIds.ContainsKey(npc.Id)) {
                        extraPairs++;
                        extraFields.Add(fieldId);
                        TestContext.Out.WriteLine($"  npc {npc.Id} of field {fieldId} row {row.Id} brings pet {pet}");
                    }
                }
            }
            foreach (int pet in fieldPets) {
                habitats++;
                if (rowPets.Contains(pet)) byRow++;
                else if (brought.Contains(pet)) {
                    byModel++;
                    byModelFields.Add(fieldId);
                    TestContext.Out.WriteLine($"  by model: field {fieldId} pet {pet} ({PetModel(pet)})");
                } else unbound.Add($"field {fieldId} pet {pet} ({PetModel(pet)})");
            }
        }
        TestContext.Out.WriteLine($"locale {locale}: {habitats} habitats on pet-rate fields, {byRow} by a petspawninfo row, " +
                                  $"{byModel} by the npc's model, {unbound.Count} by none; " +
                                  $"{extraPairs} npc-row pairs bring a pet by model, on {extraFields.Count} fields");
        foreach (string line in unbound) TestContext.Out.WriteLine($"  none: {line}");
        Assert.That(byModel, Is.GreaterThan(0));
        Assert.That(unbound, Is.Empty);
        // A pet by model comes only on a field that needed one: a field whose habitats petspawninfo binds gains no pet.
        Assert.That(extraFields, Is.SubsetOf(byModelFields), "fields where a row npc brings a pet by model");
    }

    // Every pet that more than one item names (Property.PetId; the Slime 61000002 beside its variant 61020002) has an
    // item whose id is the pet's id, and the pet-to-item index TryGetPet reads (ItemMetadataStorage.IndexPetItem) keeps
    // that item whatever the row order: the wild pet spawns and is caught as the item the pet quests ask for (90000794
    // asks for 61000002, riyukuro/MS2Godot#210).
    [Test]
    public void EveryPetNamedBySeveralItems_KeepsItsOwnItem() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        MapPropertyDataTests.Load(); // the feature filter the ingest sets
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        PackTables.Load(xml, locale);
        var mapper = new ItemMapper(xml, "en", false, played);
        mapper.Process();
        List<ItemMetadata> petItems = mapper.Results.Where(item => item.Property.PetId > 0).ToList();
        var forward = new Dictionary<int, ItemMetadata>();
        var backward = new Dictionary<int, ItemMetadata>();
        foreach (ItemMetadata item in petItems) ItemMetadataStorage.IndexPetItem(forward, item);
        for (int i = petItems.Count - 1; i >= 0; i--) ItemMetadataStorage.IndexPetItem(backward, petItems[i]);

        var groups = petItems.GroupBy(item => item.Property.PetId).Where(group => group.Count() > 1).OrderBy(group => group.Key).ToList();
        TestContext.Out.WriteLine($"locale {locale}: {petItems.Count} pet items, {groups.Count} pets named by more than one item");
        Assert.That(groups, Is.Not.Empty);
        Assert.That(groups.Select(group => group.Key), Does.Contain(61000002), "the Slime is named by more than one item");
        Assert.Multiple(() => {
            foreach (IGrouping<int, ItemMetadata> group in groups) {
                string items = string.Join(", ", group.Select(item => item.Id).Order());
                Assert.That(group.Any(item => item.Id == group.Key), Is.True, $"pet {group.Key} has its own item among {items}");
                Assert.That(forward[group.Key].Id, Is.EqualTo(group.Key), $"pet {group.Key} ({items}), rows as read");
                Assert.That(backward[group.Key].Id, Is.EqualTo(group.Key), $"pet {group.Key} ({items}), rows reversed");
            }
        });
    }

    // Every npc a map's spawn point names that has a pet row (PetMetadata.NpcId) comes as a wild pet: the point finds
    // the pet's item (SpawnPointRules.PetItemOf over the pet-to-item index) and spawns it as a field pet. Of the
    // points, only 63000056's three name a pet (the hungry slime 61000002, the field of pet guide quests 90000792 to
    // 90000794); as plain npcs they fought as monsters and could not take candy. Needs MS2_DATA_FOLDER with Xml.m2d
    // and Resource/Exported.m2d.
    [Test]
    public void EverySpawnPointPet_HasThePetItemItSpawnsAs() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? census = MapXBlockCensus.Maps();
        if (census == null) {
            Assert.Ignore("MS2_DATA_FOLDER has no Resource/Exported.m2d");
        }
        MapPropertyDataTests.Load(); // the feature filter the ingest sets
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
        var pets = new PetMapper(xml);
        pets.Process();
        Dictionary<int, PetMetadata> petByNpc = pets.Results.GroupBy(pet => pet.NpcId).ToDictionary(group => group.Key, group => group.First());
        PackTables.Load(xml, locale);
        var items = new ItemMapper(xml, "en", false, played);
        items.Process();
        var petToItem = new Dictionary<int, ItemMetadata>();
        foreach (ItemMetadata item in items.Results.Where(item => item.Property.PetId > 0)) ItemMetadataStorage.IndexPetItem(petToItem, item);

        var found = new List<string>();
        Assert.Multiple(() => {
            foreach ((string xblock, MapXBlockCensus.Map map) in census!.OrderBy(entry => entry.Key)) {
                foreach (int npcId in map.PointNpcs.Where(petByNpc.ContainsKey)) {
                    ItemMetadata? item = SpawnPointRules.PetItemOf(npcId, petByNpc.GetValueOrDefault, petToItem.GetValueOrDefault);
                    found.Add($"{xblock} npc {npcId} item {item?.Id}");
                    Assert.That(item?.Property.PetId, Is.EqualTo(petByNpc[npcId].Id), $"{xblock}: point npc {npcId} has its pet's item");
                }
            }
        });
        TestContext.Out.WriteLine($"locale {locale}: {found.Count} spawn point npcs with a pet row");
        foreach (string line in found) TestContext.Out.WriteLine("  " + line);
        Assert.That(found.Where(line => line.StartsWith("63000056") && line.Contains("npc 61000002 item 61000002")).Count(), Is.EqualTo(3),
            "63000056's three hungry slime points");
    }
}
