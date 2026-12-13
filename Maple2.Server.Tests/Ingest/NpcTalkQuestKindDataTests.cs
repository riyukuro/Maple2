using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.Parser.Tools;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;

namespace Maple2.Server.Tests.Ingest;

// Every epic (main) quest whose start or complete npc is of kind 100-108 (sky fortress, kritias, humanitas), as the
// ingest maps the data pack (with the played client's pack when MS2_PLAYED_CLIENT_XML names one): the talk with that
// npc offers the quest. Those kinds used to get the npc's own window alone (CNpc::GetTalkUiId), so the quest was never
// played, while the client plays the server's script for any npc kind (UITalkManager::OnTalkPacket mode 1,
// client/ms2/uitalkcinematic.cpp:973). The quest's requirements are left out: this is about the npc's kind, not the
// player's level or earlier quests. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d): the test calls
// Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class NpcTalkQuestKindDataTests {
    private static (List<QuestMetadata> Quests, Dictionary<int, int> Kinds) Load() {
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
            // The npc's kind as its xml gives it (the first <basic kind>): the pack's npc/<id>.xml files, then the played
            // client's <npc> rows, which win. The mapper's feature filter is left out, so no npc of a quest step is dropped.
            var kinds = new Dictionary<int, int>();
            foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("npc/", StringComparison.OrdinalIgnoreCase))) {
                if (int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id) && FirstKind(reader.GetXmlDocument(file).DocumentElement) is { } kind) {
                    kinds[id] = kind;
                }
            }
            foreach (PackFileEntry file in played?.Files.Where(file => file.Name.StartsWith("npc/", StringComparison.OrdinalIgnoreCase) || file.Name.StartsWith("table/npc", StringComparison.OrdinalIgnoreCase)) ?? []) {
                foreach (XmlElement row in played!.GetXmlDocument(file).DocumentElement?.SelectNodes("npc")?.OfType<XmlElement>() ?? []) {
                    if (int.TryParse(row.GetAttribute("id"), out int id) && FirstKind(row) is { } kind) {
                        kinds[id] = kind;
                    }
                }
            }
            return (quests.ToList(), kinds);
        } finally {
            FeatureLocaleFilter.Features = features;
            played?.Dispose();
        }
    }

    private static int? FirstKind(XmlElement? element) {
        XmlElement? basic = element?.SelectSingleNode(".//basic[@kind]") as XmlElement;
        return int.TryParse(basic?.GetAttribute("kind"), out int kind) ? kind : null;
    }

    // The quest with its requirements and event tag left out, as a quest the player can take.
    internal static QuestMetadata Open(QuestMetadata quest) {
        QuestMetadata neutral = TestGameSession.QuestData(quest.Id);
        return quest with {
            Require = neutral.Require,
            Basic = quest.Basic with { EventTag = string.Empty, Disabled = false, NotInPlayedClient = false, AutoStart = false },
        };
    }

    [Test]
    public void EveryEpicQuestStepOnAnNpcOfKind100To108_IsOffered() {
        (List<QuestMetadata> quests, Dictionary<int, int> kinds) = Load();
        var steps = new List<(QuestMetadata Quest, int Npc, int Kind, bool Start)>();
        foreach (QuestMetadata quest in quests.Where(quest => quest.Basic is { Type: QuestType.EpicQuest, Disabled: false, NotInPlayedClient: false })) {
            foreach ((int npc, bool start) in new[] { (quest.Basic.StartNpc, true), (quest.Basic.CompleteNpc, false) }) {
                if (npc != 0 && kinds.TryGetValue(npc, out int kind) && kind is >= 100 and <= 108) {
                    steps.Add((quest, npc, kind, start));
                }
            }
        }
        var failures = new List<string>();
        foreach ((QuestMetadata quest, int npcId, int kind, bool start) in steps) {
            (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(npcId, kind);
            QuestMetadata open = Open(quest);
            // Started and completed quests of the other end are not held: the step is the only one the player is on.
            NpcTalkQuestKindTests.Offer(test, session, open, start ? null : QuestState.Started);
            NpcTalkQuestKindTests.Talk(session, npc);
            if (session.NpcScript?.State?.Type != ScriptStateType.Quest) {
                failures.Add($"quest {quest.Id} {(start ? "start" : "complete")} npc {npcId} (kind {kind}): no quest talk");
            }
        }
        TestContext.Out.WriteLine($"{steps.Count} steps of {quests.Count(quest => quest.Basic.Type == QuestType.EpicQuest)} epic quests meet an npc of kind 100-108, {failures.Count} fail");
        Assert.That(steps, Is.Not.Empty, "no epic quest step on an npc of kind 100-108: the sweep checks nothing");
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
    }
}
