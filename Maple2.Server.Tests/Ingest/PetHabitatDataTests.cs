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

        int habitats = 0, byRow = 0, byModel = 0, extraNpcs = 0;
        var unbound = new List<string>();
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
                        extraNpcs++;
                        TestContext.Out.WriteLine($"  npc {npc.Id} of field {fieldId} row {row.Id} brings pet {pet}");
                    }
                }
            }
            foreach (int pet in fieldPets) {
                habitats++;
                if (rowPets.Contains(pet)) byRow++;
                else if (brought.Contains(pet)) {
                    byModel++;
                    TestContext.Out.WriteLine($"  by model: field {fieldId} pet {pet} ({PetModel(pet)})");
                } else unbound.Add($"field {fieldId} pet {pet} ({PetModel(pet)})");
            }
        }
        TestContext.Out.WriteLine($"locale {locale}: {habitats} habitats on pet-rate fields, {byRow} by a petspawninfo row, " +
                                  $"{byModel} by the npc's model, {unbound.Count} by none; " +
                                  $"{extraNpcs} row npcs bring a pet by model");
        foreach (string line in unbound) TestContext.Out.WriteLine($"  none: {line}");
        Assert.That(byModel, Is.GreaterThan(0));
        Assert.That(unbound, Is.Empty);
    }
}
