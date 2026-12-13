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
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// Every quest of the data pack with useReEntryHiddenMap, read as the ingest maps it from the pack's own quest files
// (QuestMapper, no played client's table), and put through the quest window's re-entry button: the first progress map
// must be a field the server can load and the played client has (QuestRules.HiddenMapEnterable). The played
// client's own quest table adds three KR quests that fail it (50001751, 50001763, 50001797): the played-client ingest
// leaves them out, and the handler refuses the button for any such map. The ingested KR table was swept in the
// metadata database. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d), LOCALE and MS2_FEATURE_ENV as
// the ingest takes them: Assert.Ignore without the data pack.
[NonParallelizable]
public class QuestReEntryDataTests {
    private static List<QuestMetadata> LoadQuests() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            var quests = new QuestMapper(reader, "en", null);
            quests.Process();
            return quests.Results.ToList();
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // The quests whose re-entry button the client shows and the handler lets through up to the map check.
    private static List<(int Quest, int Map)> ReEntryTargets(IEnumerable<QuestMetadata> quests) {
        return quests
            .Where(quest => quest.Basic.UseReEntryHiddenMap && quest.Basic.ProgressMaps is { Length: > 0 } && quest.Basic.ProgressMaps[0] != 0)
            .Select(quest => (quest.Id, quest.Basic.ProgressMaps![0]))
            .OrderBy(target => target.Id)
            .ToList();
    }

    [Test]
    public void EveryReEntryTargetOfThePack_IsAMapTheServerCanEnter() {
        Dictionary<int, MapMetadata> maps = MapPropertyDataTests.Load().Maps;
        List<(int Quest, int Map)> targets = ReEntryTargets(LoadQuests());
        List<string> refused = [];
        foreach ((int quest, int map) in targets) {
            bool inMetadata = maps.TryGetValue(map, out MapMetadata? row);
            if (!QuestRules.HiddenMapEnterable(inMetadata, row?.Property.NotInPlayedClient ?? false)) {
                refused.Add($"{quest}>{map}{(inMetadata ? ":notInPlayedClient" : ":noMap")}");
            }
        }
        TestContext.Out.WriteLine($"pack re-entry quests: {targets.Count}, distinct first maps: {targets.Select(target => target.Map).Distinct().Count()}, "
                                  + $"refused: {refused.Count} ({string.Join(' ', refused)})");
        Assert.That(targets, Is.Not.Empty, "the data pack has re-entry quests");
        Assert.That(refused, Is.Empty, "a re-entry quest of the pack names a map the server cannot enter");
    }
}
