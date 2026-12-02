using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Trigger.Helpers;

namespace Maple2.Server.Tests.Ingest;

// What the ids of the trigger actions with an ignore_player flag name, over every trigger script of the data pack and
// the trigger boxes and npc spawn points of the xblock of the same name. add_buff is the one action that has the flag
// (999991_zakumarmsudden.xml gives Zakum's body its invincibility with spawn point ids 2011 and 2012, 02000426_bf has
// no trigger box of those ids), so the ids are boxes whose monsters take the effect, or spawn points whose monsters do.
// Needs MS2_DATA_FOLDER (the data pack folder, with Xml.m2d and Resource/Exported.m2d) and optionally
// MS2_PLAYED_CLIENT_XML; without a pack every test here is ignored.
[NonParallelizable]
public class TriggerBuffTargetDataTests {
    private record Ids(HashSet<int> Boxes, HashSet<int> Spawns);

    private static List<TriggerMetadata>? scripts;
    private static Dictionary<string, Ids>? maps;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Xml.m2d");
        }
        if (scripts != null) {
            return;
        }

        using var dataReader = new M2dReader(Path.Combine(root, "Xml.m2d"));
        M2dReader? playedReader = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        try {
            var mapper = new TriggerMapper(dataReader, playedReader);
            mapper.Process();
            scripts = mapper.Results.ToList();
        } finally {
            playedReader?.Dispose();
        }

        using var exported = new M2dReader(Path.Combine(root, "Resource/Exported.m2d"));
        var parser = new XBlockParser(exported, new FlatTypeIndex(exported));
        var found = new ConcurrentDictionary<string, Ids>();
        foreach ((string xblock, var entities) in parser.Parallel()) {
            var ids = new Ids([], []);
            foreach (IMS2TriggerBox box in entities.OfType<IMS2TriggerBox>()) {
                ids.Boxes.Add((int) box.TriggerObjectID);
            }
            foreach (ISpawnPointNPC spawn in entities.OfType<ISpawnPointNPC>()) {
                ids.Spawns.Add((int) spawn.SpawnPointID);
            }
            found[xblock.ToLower()] = ids;
        }
        maps = new Dictionary<string, Ids>(found);
    }

    // Every action that has an ignore_player attribute, by action name.
    [Test]
    public void OnlyAddBuffHasTheIgnorePlayerFlag() {
        var byAction = new SortedDictionary<string, int>();
        foreach (XmlNode node in Actions().Select(row => row.Node)) {
            if (node.Attributes?["ignore_player"] != null) {
                byAction[node.Attributes["name"]?.Value ?? "?"] = byAction.GetValueOrDefault(node.Attributes["name"]?.Value ?? "?") + 1;
            }
        }
        TestContext.Out.WriteLine("ignore_player on: " + string.Join(", ", byAction.Select(pair => $"{pair.Key} x{pair.Value}")));
        Assert.That(byAction.Keys, Is.EqualTo(new[] { "add_buff" }));
    }

    // Each id of an add_buff with ignore_player is a trigger box or an npc spawn point of its map, or the whole-field
    // 0 / -1; the monsters the server finds for it (TriggerContext.MonstersOfSpawnPointsOrInBox) are those of the box and of the point.
    [Test]
    public void EveryIgnorePlayerBuff_NamesABoxOrASpawnPointOfItsMap() {
        int rows = 0;
        int boxOnly = 0;
        int spawnOnly = 0;
        int both = 0;
        int all = 0;
        var unknown = new List<string>();
        foreach ((TriggerMetadata script, XmlNode node) in Actions()) {
            if (node.Attributes?["name"]?.Value != "add_buff" || !TriggerFunctionMapping.ParseBool(node.Attributes["ignore_player"]?.Value)) {
                continue;
            }
            rows++;
            int[] ids = TriggerFunctionMapping.ParseIntArray(node.Attributes["box_ids"]?.Value);
            if (ids.Length == 0 || ids[0] <= 0) {
                all++;
                continue;
            }
            Ids map = maps!.GetValueOrDefault(script.MapXBlock.ToLower()) ?? new Ids([], []);
            foreach (int id in ids) {
                bool box = map.Boxes.Contains(id);
                bool spawn = map.Spawns.Contains(id);
                if (box && spawn) {
                    both++;
                } else if (box) {
                    boxOnly++;
                } else if (spawn) {
                    spawnOnly++;
                } else {
                    unknown.Add($"{script.MapXBlock}/{script.Name}: {id}");
                }
            }
        }
        TestContext.Out.WriteLine($"xblocks {maps!.Count}, with trigger boxes {maps.Values.Count(m => m.Boxes.Count > 0)}, with spawn points {maps.Values.Count(m => m.Spawns.Count > 0)}");
        TestContext.Out.WriteLine($"{rows} ignore_player buffs: whole field {all}; ids that are a box only {boxOnly}, a spawn point only {spawnOnly}, both {both}, neither {unknown.Count}");
        Assert.That(rows, Is.GreaterThan(0));
        Assert.That(unknown, Is.Empty, string.Join("\n", unknown.Distinct().Take(40)));
    }

    private static IEnumerable<(TriggerMetadata Script, XmlNode Node)> Actions() {
        foreach (TriggerMetadata script in scripts!) {
            var document = new XmlDocument();
            document.LoadXml(script.Xml);
            foreach (XmlNode node in document.SelectNodes("//action")!) {
                yield return (script, node);
            }
        }
    }
}
