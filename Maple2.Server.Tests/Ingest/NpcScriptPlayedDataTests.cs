using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using M2dXmlGenerator;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;

namespace Maple2.Server.Tests.Ingest;

// The npc scripts only the played client has (script/npc/npcscript_final.xml), over the data as the ingest maps it.
// The data pack's per-npc files lack some npcs the played client scripts, and an npc with no script row answers its
// talk with Close (NpcTalkHandler.BeginTalk), so a talk_in on one of its scripts never counts: KR main quest 10003456
// waits on talk_in code 11004865 target 10, a script only the played client has. Needs MS2_DATA_FOLDER (the data
// pack's folder, with Xml.m2d) and MS2_PLAYED_CLIENT_XML (the played client's Xml.m2d): Assert.Ignore without them,
// so CI runs none of it.
[NonParallelizable]
public class NpcScriptPlayedDataTests {
    private const int TalkNpc = 11004865, TalkQuest = 10003456, TalkScript = 10;

    private sealed record Data(string Locale, Dictionary<int, ScriptMetadata> Scripts, HashSet<int> PackListed, HashSet<int> PackNpcs,
        Dictionary<int, XmlElement> PlayedNpcs, Dictionary<int, int> Kept, Dictionary<string, int> Dropped, Dictionary<int, QuestMetadata> Quests);
    private static Data? data;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        if (data != null) {
            return;
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var played = new M2dReader(playedPath!);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's.
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            Dictionary<string, int>? enabled = FeatureLevels.PlayedEnabled(played, locale, env, out int _);
            if (enabled != null) {
                FeatureLocaleFilter.Features = enabled;
            }
            IReadOnlyList<ScriptMetadata> scripts = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedPath,
                language => new ScriptMapper(reader, language, played));
            IReadOnlyList<QuestMetadata> quests = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedPath,
                language => new QuestMapper(reader, language, played));
            // The npcs the pack gives a script state that passes the filter (a row of its own); the pack lists more npcs.
            var listed = new HashSet<int>();
            var pack = new HashSet<int>();
            foreach ((int id, Maple2.File.Parser.Xml.Script.NpcScript script) in new Maple2.File.Parser.ScriptParser(reader, "en").ParseNpc()) {
                listed.Add(id);
                if (script.job != null || script.select.Count > 0 || script.script.Count > 0) {
                    pack.Add(id);
                }
            }
            // The played client's npcs, read as the client reads its npc files (PlayedClientScripts.IsNpcFile).
            var playedNpcs = new Dictionary<int, XmlElement>();
            foreach (var file in played.Files.Where(file => PlayedClientScripts.IsNpcFile(file.Name)
                         && file.Name.EndsWith(ScriptMapper.PlayedNpcScriptFile, StringComparison.OrdinalIgnoreCase))) {
                foreach (XmlElement npc in played.GetXmlDocument(file).DocumentElement!.ChildNodes.OfType<XmlElement>().Where(node => node.Name == "npc")) {
                    playedNpcs.TryAdd(int.Parse(npc.GetAttribute("id")), npc);
                }
            }
            // Kept states per played npc, under the filter the ingest ran with; the drop reasons of the rest.
            var kept = new Dictionary<int, int>();
            var dropped = new Dictionary<string, int>();
            foreach ((int id, XmlElement npc) in playedNpcs) {
                kept[id] = KeptStates(npc);
                if (kept[id] == 0 && !pack.Contains(id)) {
                    foreach (string reason in DropReasons(npc)) {
                        dropped[reason] = dropped.GetValueOrDefault(reason) + 1;
                    }
                }
            }
            data = new Data(locale,
                scripts.Where(script => script.Type == ScriptType.Npc).ToDictionary(script => script.Id),
                listed, pack, playedNpcs, kept, dropped, quests.ToDictionary(quest => quest.Id));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    private static bool Available(XmlElement node) =>
        FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"));

    // The states of a played <npc> the client keeps: a <select>, <job> or <script> that passes the feature and locale
    // test, less a <script> with randomPick 1 and no content (LoadNpcTalks, commonfiles/talkscript.cpp:708).
    private static int KeptStates(XmlElement npc) => npc.ChildNodes.OfType<XmlElement>()
        .Where(node => node.Name is "select" or "job" or "script" && Available(node))
        .Count(node => !(node.Name == "script" && node.GetAttribute("randomPick") == "1"
                         && !node.ChildNodes.OfType<XmlElement>().Any(child => child.Name == "content")));

    private static IEnumerable<string> DropReasons(XmlElement npc) {
        List<XmlElement> states = npc.ChildNodes.OfType<XmlElement>().Where(node => node.Name is "select" or "job" or "script").ToList();
        if (states.Count == 0) {
            yield return "no state";
            yield break;
        }
        foreach (string reason in states.Select(node =>
                     !FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) ? $"feature {node.GetAttribute("feature")}"
                     : !FeatureLocaleFilter.HasLocale(node.GetAttribute("locale")) ? $"locale {node.GetAttribute("locale")}"
                     : "randomPick with no content").Distinct()) {
            yield return reason;
        }
    }

    [Test]
    public void TheMainQuestTalkNpc_GetsThePlayedClientScript() {
        if (data!.Locale != "KR") {
            Assert.Ignore("11004865 is checked on the KR data");
        }
        Assert.That(data.PackNpcs, Does.Not.Contain(TalkNpc), "the data pack scripts 11004865: the check checks nothing");
        TestContext.Out.WriteLine($"11004865 listed by the data pack: {data.PackListed.Contains(TalkNpc)}");
        Assert.That(data.Scripts.TryGetValue(TalkNpc, out ScriptMetadata? script), Is.True, "no script row for 11004865");
        Assert.Multiple(() => {
            Assert.That(script!.States.TryGetValue(0, out ScriptState? select) ? select.Type : (ScriptStateType?) null, Is.EqualTo(ScriptStateType.Select));
            Assert.That(script.States.TryGetValue(TalkScript, out ScriptState? talk) ? talk.Type : (ScriptStateType?) null, Is.EqualTo(ScriptStateType.Script));
            Assert.That(talk?.Contents, Is.Not.Empty);
        });
    }

    // The talk to 11004865 with 10003456 started opens script 10, and the quest's talk_in on it counts.
    [Test]
    public void TheMainQuestTalk_OpensScript10AndCounts() {
        if (data!.Locale != "KR") {
            Assert.Ignore("10003456 is checked on the KR data");
        }
        Assert.That(data.Quests.TryGetValue(TalkQuest, out QuestMetadata? quest), Is.True, "no quest 10003456");
        int talkIn = Array.FindIndex(quest!.Conditions, condition => condition.Type == ConditionType.talk_in);
        Assert.That(talkIn, Is.GreaterThanOrEqualTo(0), "10003456 has no talk_in");
        Assert.That(quest.Conditions[talkIn].Codes?.Integers, Does.Contain(TalkNpc));
        Assert.That(data.Scripts.TryGetValue(TalkNpc, out ScriptMetadata? script), Is.True, "no script row for 11004865");

        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(TalkNpc, 0);
        test.Register(script!);
        Quest started = test.StartQuest(quest);
        NpcTalkQuestKindTests.Talk(session, npc);

        Assert.Multiple(() => {
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(TalkScript));
            Assert.That(started.Conditions[talkIn].Counter, Is.EqualTo(1));
        });
    }

    // Whole list: every npc of the played client's npcscript_final.xml with a state the client keeps has a script
    // row: the data pack's when the pack scripts it, else the played client's.
    [Test]
    public void EveryPlayedClientNpc_HasAScriptRow() {
        var missing = new List<string>();
        int fromPack = 0, fromPlayed = 0, filled = 0, noKeptState = 0;
        foreach ((int id, XmlElement npc) in data!.PlayedNpcs) {
            if (data.PackNpcs.Contains(id)) {
                fromPack++;
                continue;
            }
            if (data.Kept[id] == 0) {
                noKeptState++;
                continue;
            }
            if (data.Scripts.ContainsKey(id)) {
                fromPlayed++;
                if (data.PackListed.Contains(id)) {
                    filled++;
                }
            } else {
                missing.Add($"npc {id}");
            }
        }
        TestContext.Out.WriteLine($"{data.Locale}: {data.PlayedNpcs.Count} played client npcs: {fromPack} scripted by the data pack, "
                                  + $"{fromPlayed} rows from the played client ({filled} of them listed by the pack with no state it keeps), {noKeptState} with no state the client keeps, {missing.Count} missing");
        foreach ((string reason, int count) in data.Dropped.OrderByDescending(entry => entry.Value).Take(15)) {
            TestContext.Out.WriteLine($"  no kept state: {count} npcs with {reason}");
        }
        Assert.That(fromPlayed + missing.Count, Is.Not.Zero, "no npc only the played client scripts: the sweep checks nothing");
        Assert.That(missing, Is.Empty, string.Join("\n", missing.Take(50)));
    }
}
