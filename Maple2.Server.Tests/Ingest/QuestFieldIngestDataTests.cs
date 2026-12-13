using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every quest the ingest maps from the data pack (with the played client's quest table when MS2_PLAYED_CLIENT_XML names
// one) keeps the quest xml's basic exceptChapterClear (CQuestData m_2f, questdata.cpp:1286) and remoteComplete
// requireDungeonClear (m_32c.m_8, questdata.cpp:1506), as the quest's own file (or the played table's row for a quest
// the pack lacks) gives them. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d): the test calls
// Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class QuestFieldIngestDataTests {
    private sealed record Raw(bool ExceptChapterClear, bool RequireDungeonClear);

    private static (List<QuestMetadata> Quests, Dictionary<int, Raw> Raw, Dictionary<int, (int Start, int Complete)>? Npcs) Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        M2dReader? played = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's when there is one.
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
                Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
                FeatureLocaleFilter.Features = playedFeatures!;
            }
            IReadOnlyList<QuestMetadata> quests = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new QuestMapper(reader, language, played));

            // The raw values: the played table's rows first, then the pack's quest files, which win (the mapper takes
            // a played row only for a quest the pack lacks).
            var raw = new Dictionary<int, Raw>();
            Dictionary<int, (int Start, int Complete)>? npcs = null;
            PackFileEntry? table = played?.Files.FirstOrDefault(file =>
                string.Equals(file.Name, PlayedClientQuests.QuestTable, StringComparison.OrdinalIgnoreCase));
            if (table != null) {
                // Read here and not through PlayedClientQuests.Npcs, which the mapper uses: the test must not share
                // the reading it checks. A row the client keeps is one whose feature is on (IsElementFeatureEnabled).
                npcs = new Dictionary<int, (int Start, int Complete)>();
                foreach (XmlElement row in played!.GetXmlDocument(table).DocumentElement?.SelectNodes("quest")?.OfType<XmlElement>() ?? []) {
                    if (int.TryParse(row.GetAttribute("id"), out int id)) {
                        raw[id] = Read(row);
                        if (id != 0 && FeatureLocaleFilter.FeatureEnabled(row.GetAttribute("feature"))) {
                            npcs[id] = (NpcOf(row, "start"), NpcOf(row, "complete"));
                        }
                    }
                }
            }
            foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("quest/", StringComparison.OrdinalIgnoreCase))) {
                if (int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id) && reader.GetXmlDocument(file).DocumentElement is { } element) {
                    raw[id] = Read(element);
                }
            }
            return (quests.ToList(), raw, npcs);
        } finally {
            FeatureLocaleFilter.Features = features;
            played?.Dispose();
        }
    }

    // The npc attribute of a table row's <start> or <complete>, 0 without one.
    private static int NpcOf(XmlElement row, string element) =>
        row[element] is { } node && int.TryParse(node.GetAttribute("npc"), out int npc) ? npc : 0;

    // Any basic or remoteComplete of the quest's xml (one per environment) with the attribute set.
    private static Raw Read(XmlElement element) {
        static bool Set(XmlElement element, string path, string attribute) =>
            element.SelectNodes(path)?.OfType<XmlElement>().Any(node => node.GetAttribute(attribute) is "1" or "true" or "True") == true;
        return new Raw(Set(element, ".//basic", "exceptChapterClear"), Set(element, ".//remoteComplete", "requireDungeonClear"));
    }

    [Test]
    public void EveryQuest_KeepsExceptChapterClearAndRequireDungeonClear() {
        (List<QuestMetadata> quests, Dictionary<int, Raw> raw, _) = Load();
        var wrongExcept = new List<int>();
        var wrongDungeon = new List<int>();
        int excepted = 0, dungeon = 0, checkedRows = 0;
        foreach (QuestMetadata quest in quests) {
            if (!raw.TryGetValue(quest.Id, out Raw? expected)) {
                continue;
            }
            checkedRows++;
            excepted += expected.ExceptChapterClear ? 1 : 0;
            dungeon += expected.RequireDungeonClear ? 1 : 0;
            if (quest.Basic.ExceptChapterClear != expected.ExceptChapterClear) {
                wrongExcept.Add(quest.Id);
            }
            if (quest.RemoteComplete.RequireDungeonClear != expected.RequireDungeonClear) {
                wrongDungeon.Add(quest.Id);
            }
        }
        TestContext.Progress.WriteLine($"quests {quests.Count}, checked {checkedRows}, exceptChapterClear {excepted}, requireDungeonClear {dungeon}");
        Assert.Multiple(() => {
            Assert.That(checkedRows, Is.GreaterThan(0));
            Assert.That(excepted, Is.GreaterThan(0), "no quest of the data has exceptChapterClear");
            Assert.That(wrongExcept, Is.Empty, $"exceptChapterClear differs: {string.Join(", ", wrongExcept.Take(20))}");
            Assert.That(wrongDungeon, Is.Empty, $"requireDungeonClear differs: {string.Join(", ", wrongDungeon.Take(20))}");
        });
    }

    // The start and complete npc of every quest the played client's table keeps (the table is the only quest data the
    // client loads, so its npcs mark and offer the quest): the quest files still name others for some quests, e.g.
    // 10003408 completes at 11000074 in the table and at 11004779 in the quest file, and 11004779 is in no field
    // of that quest's map. The sweep goes over the table's rows, so a row the mapper leaves out fails it too.
    // Needs MS2_PLAYED_CLIENT_XML too.
    [Test]
    public void EveryQuestOfThePlayedTable_HasItsStartAndCompleteNpc() {
        (List<QuestMetadata> quests, _, Dictionary<int, (int Start, int Complete)>? npcs) = Load();
        if (npcs == null) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to a played client's Xml.m2d with a quest table");
        }
        Dictionary<int, QuestMetadata> mapped = quests.GroupBy(quest => quest.Id).ToDictionary(group => group.Key, group => group.First());
        var missing = new List<int>();
        var wrong = new List<string>();
        foreach ((int id, (int Start, int Complete) expected) in npcs!) {
            if (!mapped.TryGetValue(id, out QuestMetadata? quest)) {
                missing.Add(id);
            } else if ((quest.Basic.StartNpc, quest.Basic.CompleteNpc) != expected) {
                wrong.Add($"{id}: {quest.Basic.StartNpc}/{quest.Basic.CompleteNpc} for {expected.Start}/{expected.Complete}");
            }
        }
        TestContext.Progress.WriteLine($"quests {quests.Count}, table rows kept {npcs!.Count}, not mapped {missing.Count}, wrong {wrong.Count}");
        Assert.Multiple(() => {
            Assert.That(npcs!, Is.Not.Empty);
            Assert.That(missing, Is.Empty, $"table rows the mapper left out: {string.Join(", ", missing.Take(20))}");
            Assert.That(wrong, Is.Empty, $"npcs differ from the table: {string.Join("; ", wrong.Take(20))}");
            Assert.That(mapped.TryGetValue(10003408, out QuestMetadata? pinned), Is.True, "quest 10003408 is not mapped");
            Assert.That((pinned?.Basic.StartNpc, pinned?.Basic.CompleteNpc), Is.EqualTo(((int?) 11004778, (int?) 11000074)));
        });
    }
}
