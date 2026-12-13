using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// Every quest the ingest maps from the data pack with a "map" condition, started inside each map the condition names
// after that field's entry was counted, counts the condition at its start (QuestManager.CountMapAtStart): none stays
// 0 until the player leaves and comes back. A field mission is started in an indoor field of its map, where the client
// tracks and accepts it (CQuestManager::vfunc_1). Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d): the
// test calls Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class QuestMapAtStartDataTests {
    private static List<QuestMetadata> Load() {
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
            return quests.ToList();
        } finally {
            FeatureLocaleFilter.Features = features;
            played?.Dispose();
        }
    }

    // The maps a condition names: its ids, or the first map of each range.
    private static IEnumerable<int> Named(ConditionMetadata condition) {
        ConditionMetadata.Parameters? codes = condition.Codes;
        if (codes == null) {
            return [];
        }
        IEnumerable<int> maps = codes.Integers ?? [];
        if (codes.Range is { } range) {
            maps = maps.Append(range.Min);
        }
        return maps.Concat((codes.Ranges ?? []).Select(item => item.Min)).Distinct();
    }

    private static MapMetadata LimitedMap(int id) =>
        TestGameSession.Map(id) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) };

    // The counter the condition has right after the quest's start in that map.
    private static int CounterAtStart(QuestMetadata data, int index, int mapId) {
        var test = new TestGameSession();
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        int[] progressMaps = data.Basic.ProgressMaps ?? [];
        var parents = new Dictionary<int, int>();
        if (data.Basic.Type == QuestType.FieldMission && progressMaps.Length > 0 && progressMaps[0] != mapId) {
            parents[mapId] = progressMaps[0];
        }
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(), parents));
        GameSession session = test.Start();
        try {
            test.EnterMap(LimitedMap(mapId));
            session.Player.Value.Character.MapId = mapId;
            session.EntryConditions();
            // Only what the start count reads: the quest's type, progress maps and conditions (no rewards, portals or
            // dispatches, which need tables of their own).
            QuestMetadata plain = TestGameSession.QuestData(data.Id, data.Basic.Type);
            test.Register(plain with {
                Basic = plain.Basic with { ProgressMaps = data.Basic.ProgressMaps },
                Conditions = data.Conditions,
            });
            Assert.That(session.Quest.Start(data.Id, bypassRequirements: true), Is.EqualTo(QuestError.none), $"{data.Id}");
            Assert.That(session.Quest.TryGetQuest(data.Id, out Quest? quest), Is.True, $"{data.Id}");
            Assert.That(test.Errors, Is.Empty, $"{data.Id}");
            return quest!.Conditions[index].Counter;
        } finally {
            session.Dispose();
        }
    }

    [Test]
    public void EveryMapCondition_CountsAStartInsideItsMap() {
        var stuck = new List<string>();
        int checkedCount = 0;
        var partyRows = new List<string>();
        foreach (QuestMetadata data in Load().OrderBy(quest => quest.Id)) {
            for (int index = 0; index < data.Conditions.Length; index++) {
                ConditionMetadata condition = data.Conditions[index];
                if (condition.Type != ConditionType.map) {
                    continue;
                }
                // A party or guild party row needs that party at the start (ConditionUtil.Check); a party fixture test covers it.
                if (condition.PartyCount > 0 || condition.GuildPartyCount > 0) {
                    partyRows.Add($"{data.Id}#{index}");
                    continue;
                }
                foreach (int mapId in Named(condition)) {
                    checkedCount++;
                    if (CounterAtStart(data, index, mapId) == 0) {
                        stuck.Add($"{data.Id}#{index}@{mapId}");
                    }
                }
            }
        }
        TestContext.Out.WriteLine($"map conditions started inside their map: {checkedCount}, stuck at 0: {stuck.Count}");
        TestContext.Out.WriteLine($"party or guild party map rows left to the party test: {partyRows.Count} ({string.Join(' ', partyRows)})");
        Assert.That(checkedCount, Is.GreaterThan(0));
        Assert.That(partyRows, Has.Count.LessThanOrEqualTo(6), "new party map rows: add them to the party test");
        Assert.That(stuck, Is.Empty);
    }
}
