using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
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
    // An action that has an ignore_player attribute, with its script's xblock and name.
    private record Row(string MapXBlock, string Script, string Action, string IgnorePlayer, string? BoxIds);

    // Only the flagged actions are kept, not the scripts (every script of the pack, which the test host would hold
    // for the rest of the run).
    private static List<Row>? rows;
    private static Dictionary<string, Ids>? maps;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Xml.m2d");
        }
        if (rows != null) {
            return;
        }

        using var dataReader = new M2dReader(Path.Combine(root, "Xml.m2d"));
        M2dReader? playedReader = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        try {
            var mapper = new TriggerMapper(dataReader, playedReader);
            mapper.Process();
            var flagged = new List<Row>();
            foreach (TriggerMetadata script in mapper.Results) {
                var document = new XmlDocument();
                document.LoadXml(script.Xml);
                foreach (XmlNode node in document.SelectNodes("//action")!) {
                    if (node.Attributes?["ignore_player"] is { } flag) {
                        flagged.Add(new Row(script.MapXBlock, script.Name, node.Attributes["name"]?.Value ?? "?", flag.Value, node.Attributes["box_ids"]?.Value));
                    }
                }
            }
            rows = flagged;
        } finally {
            playedReader?.Dispose();
        }

        maps = MapXBlockCensus.Maps()!.ToDictionary(pair => pair.Key, pair => new Ids(pair.Value.Boxes, pair.Value.Spawns));
    }

    // Every action that has an ignore_player attribute, by action name.
    [Test]
    public void OnlyAddBuffHasTheIgnorePlayerFlag() {
        var byAction = new SortedDictionary<string, int>();
        foreach (Row row in rows!) {
            byAction[row.Action] = byAction.GetValueOrDefault(row.Action) + 1;
        }
        TestContext.Out.WriteLine("ignore_player on: " + string.Join(", ", byAction.Select(pair => $"{pair.Key} x{pair.Value}")));
        Assert.That(byAction.Keys, Is.EqualTo(new[] { "add_buff" }));
    }

    // Each id of an add_buff with ignore_player is a trigger box or an npc spawn point of its map, or the whole-field
    // 0 / -1; the monsters the server finds for it (TriggerContext.MonstersOfSpawnPointsOrInBox) are those of the box and of the point.
    [Test]
    public void EveryIgnorePlayerBuff_NamesABoxOrASpawnPointOfItsMap() {
        int buffs = 0;
        int boxOnly = 0;
        int spawnOnly = 0;
        int both = 0;
        int all = 0;
        var unknown = new List<string>();
        foreach (Row row in rows!) {
            if (row.Action != "add_buff" || !TriggerFunctionMapping.ParseBool(row.IgnorePlayer)) {
                continue;
            }
            buffs++;
            int[] ids = TriggerFunctionMapping.ParseIntArray(row.BoxIds);
            if (ids.Length == 0 || ids[0] <= 0) {
                all++;
                continue;
            }
            Ids map = maps!.GetValueOrDefault(row.MapXBlock.ToLower()) ?? new Ids([], []);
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
                    unknown.Add($"{row.MapXBlock}/{row.Script}: {id}");
                }
            }
        }
        TestContext.Out.WriteLine($"xblocks {maps!.Count}, with trigger boxes {maps.Values.Count(m => m.Boxes.Count > 0)}, with spawn points {maps.Values.Count(m => m.Spawns.Count > 0)}");
        TestContext.Out.WriteLine($"{buffs} ignore_player buffs: whole field {all}; ids that are a box only {boxOnly}, a spawn point only {spawnOnly}, both {both}, neither {unknown.Count}");
        Assert.That(buffs, Is.GreaterThan(0));
        Assert.That(unknown, Is.Empty, string.Join("\n", unknown.Distinct().Take(40)));
    }
}
