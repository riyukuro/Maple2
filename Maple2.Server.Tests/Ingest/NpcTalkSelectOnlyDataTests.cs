using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using M2dXmlGenerator;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Game.PacketHandlers;

namespace Maple2.Server.Tests.Ingest;

// The select-only talk over the data as the ingest maps it (with the played client's pack when MS2_PLAYED_CLIENT_XML
// names one): every npc whose script has a select state and no job or pick script, with no shop and no window of its
// kind, answers its talk with its select page (flag 8). Before, such a talk answered flags 0, which the client has no
// page for (UITalkManager::FindTalkScript, client/ms2/uitalkcinematic.cpp:1945). The same load also checks the answers
// that stay: such an npc with a quest it offers (KR 11001612) answers Quest alone, a bank npc with a select-only script
// answers its window, and an npc with no script closes. The condition tables are left empty, so no script of the npc
// fails a condition here (NpcTalkSelectOnlyTests covers that route). Needs MS2_DATA_FOLDER (the data pack's folder,
// with Xml.m2d): the test calls Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class NpcTalkSelectOnlyDataTests {
    private const int Codea = 11001612;

    private sealed record Data(string Locale, List<ScriptMetadata> Scripts, Dictionary<int, NpcMetadata> Npcs, List<QuestMetadata> Quests);
    private static Data? data;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (data != null) {
            return;
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's when there is one.
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? enabled = FeatureLevels.PlayedEnabled(played, locale, env, out int _);
                if (enabled != null) {
                    FeatureLocaleFilter.Features = enabled;
                }
            }
            IReadOnlyList<ScriptMetadata> scripts = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new ScriptMapper(reader, language, played));
            IReadOnlyList<NpcMetadata> npcs = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new NpcMapper(reader, language, played));
            IReadOnlyList<QuestMetadata> quests = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new QuestMapper(reader, language, played));
            var byId = new Dictionary<int, NpcMetadata>();
            foreach (NpcMetadata npc in npcs) {
                byId[npc.Id] = npc;
            }
            data = new Data(locale, scripts.Where(script => script.Type == ScriptType.Npc).ToList(), byId, quests.ToList());
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // The kinds the talk answers with their window (NpcTalkHandler.BeginTalk).
    private static bool WindowKind(int kind) => kind == 2 || kind is >= 30 and < 40 || kind is 86 or 88 or 501 || kind is >= 100 and <= 108;

    // A script with a select state and no job or pick script.
    private static bool SelectOnly(ScriptMetadata script) =>
        script.States.Values.Any(state => state.Type == ScriptStateType.Select)
        && !script.States.Values.Any(state => state.Type == ScriptStateType.Job || state.Pick);

    private static (TestGameSession Test, GameSession Session, FieldNpc Npc) Talk(NpcMetadata metadata, ScriptMetadata? script, QuestMetadata? quest = null) {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(metadata.Id, metadata.Basic.Kind, metadata.Basic.ShopId);
        if (script != null) {
            test.Register(script);
        }
        if (quest != null) {
            NpcTalkQuestKindTests.Offer(test, session, quest, null);
        }
        NpcTalkQuestKindTests.Talk(session, npc);
        return (test, session, npc);
    }

    private static string Show(List<(byte Command, byte Flags)> responds) => string.Join(" ", responds.Select(r => $"({r.Command},{r.Flags})"));

    [Test]
    public void EverySelectOnlyNpc_AnswersWithItsSelectPage() {
        List<ScriptMetadata> route = data!.Scripts.Where(script => data.Npcs.TryGetValue(script.Id, out NpcMetadata? npc)
            && npc.Basic.ShopId == 0 && !WindowKind(npc.Basic.Kind) && SelectOnly(script)).ToList();
        var failures = new List<string>();
        foreach (ScriptMetadata script in route) {
            (TestGameSession test, GameSession session, _) = Talk(data.Npcs[script.Id], script);
            List<(byte Command, byte Flags)> responds = NpcTalkSelectOnlyTests.Responds(test);
            if (responds.Count != 1 || responds[0] != (1, (byte) NpcTalkType.Select) || session.NpcScript?.State?.Type != ScriptStateType.Select) {
                failures.Add($"npc {script.Id} (kind {data.Npcs[script.Id].Basic.Kind}): {Show(responds)}, state {session.NpcScript?.State?.Type}");
            }
        }
        TestContext.Out.WriteLine($"{data.Locale}: {route.Count} select-only npcs, {failures.Count} fail");
        Assert.That(route, Is.Not.Empty, "no select-only npc: the sweep checks nothing");
        if (data.Locale == "KR") {
            Assert.That(route.Select(script => script.Id), Does.Contain(Codea));
        }
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
    }

    // A select-only npc with a quest it starts answers Quest alone, as the original server answers such npcs (04).
    [Test]
    public void ASelectOnlyNpcWithAQuest_AnswersWithTheQuestAlone() {
        if (data!.Locale != "KR") {
            Assert.Ignore("11001612 is checked on the KR data");
        }
        ScriptMetadata script = data.Scripts.Single(s => s.Id == Codea);
        QuestMetadata? quest = data.Quests.FirstOrDefault(q => q.Basic.StartNpc == Codea && q.Basic is { Disabled: false, NotInPlayedClient: false });
        Assert.That(quest, Is.Not.Null, "no quest starts at 11001612");
        (TestGameSession test, GameSession session, _) = Talk(data.Npcs[Codea], script, NpcTalkQuestKindDataTests.Open(quest!));
        Assert.Multiple(() => {
            Assert.That(NpcTalkSelectOnlyTests.Responds(test), Is.EqualTo(new[] { ((byte) 1, (byte) NpcTalkType.Quest) }), $"quest {quest!.Id}");
            Assert.That(session.NpcScript?.State?.Type, Is.EqualTo(ScriptStateType.Quest));
        });
    }

    // Every bank npc (kind 2) with a select-only script answers its window alone, as the original server does (01).
    [Test]
    public void EverySelectOnlyBankNpc_AnswersWithItsWindow() {
        List<ScriptMetadata> banks = data!.Scripts.Where(script => data.Npcs.TryGetValue(script.Id, out NpcMetadata? npc)
            && npc.Basic.ShopId == 0 && npc.Basic.Kind == 2 && SelectOnly(script)).ToList();
        var failures = new List<string>();
        foreach (ScriptMetadata script in banks) {
            (TestGameSession test, _, _) = Talk(data.Npcs[script.Id], script);
            List<(byte Command, byte Flags)> responds = NpcTalkSelectOnlyTests.Responds(test);
            if (responds.Count != 1 || responds[0] != (1, (byte) NpcTalkType.Dialog)) {
                failures.Add($"npc {script.Id}: {Show(responds)}");
            }
        }
        TestContext.Out.WriteLine($"{data.Locale}: {banks.Count} select-only bank npcs, {failures.Count} fail");
        Assert.That(banks, Is.Not.Empty, "no select-only bank npc: the check checks nothing");
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
    }

    // Every npc (11xxxxxx) with no script, no shop and no window of its kind still closes the talk.
    [Test]
    public void EveryNpcWithNoScript_StillCloses() {
        var scripted = data!.Scripts.Select(script => script.Id).ToHashSet();
        List<NpcMetadata> bare = data.Npcs.Values.Where(npc => npc.Id / 1_000_000 == 11 && !scripted.Contains(npc.Id)
            && npc.Basic.ShopId == 0 && !WindowKind(npc.Basic.Kind)).ToList();
        var failures = new List<string>();
        foreach (NpcMetadata npc in bare) {
            (TestGameSession test, GameSession session, _) = Talk(npc, null);
            List<(byte Command, byte Flags)> responds = NpcTalkSelectOnlyTests.Responds(test);
            if (responds.Count != 1 || responds[0] != (0, 0) || session.NpcScript != null) {
                failures.Add($"npc {npc.Id} (kind {npc.Basic.Kind}): {Show(responds)}");
            }
        }
        TestContext.Out.WriteLine($"{data.Locale}: {bare.Count} npcs with no script, {failures.Count} fail");
        Assert.That(bare, Is.Not.Empty, "no npc without a script: the check checks nothing");
        Assert.That(failures, Is.Empty, string.Join("\n", failures));
    }
}
