using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A quest talk: its own script conditions (questScriptCondition, keyed by the quest id), the quests an npc's talk lists
// (only those with a talk for their state; the client opens the first listed one's talk when it shows no pick menu,
// UITalkManager::FindTalkScript, uitalkcinematic.cpp:1953-1956), a negated buff condition, the close for a quest with
// no script (NpcTalk 7) and the first page's enter function. The npc, quest and item ids are made up.
public class NpcTalkQuestScriptTests {
    private const int NpcId = 11900003, NoScriptQuest = 10000011, ScriptQuest = 10000012, Present = 30000145, FromMap = 2000001, ToMap = 2000002;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;

    private static FieldNpc Npc(int kind = 0) {
        var basic = new NpcMetadataBasic(0, 0, 0, kind, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(NpcId, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", Any)!.SetValue(npc, new Npc(metadata, null));
        typeof(Actor<Npc>).GetField("<Transform>k__BackingField", Any)!.SetValue(npc, new Transform());
        typeof(FieldNpc).GetField(nameof(FieldNpc.SpawnAnimation), Any)!.SetValue(npc, "spawn");
        return npc;
    }

    private static MapMetadata Field(int id) {
        MapMetadata map = TestGameSession.Map(id);
        return map with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], false, false, false, false, false, false, false) };
    }

    private static ScriptMetadata NpcPickScript(int scriptId = 10, ScriptStateType type = ScriptStateType.Script) => new(NpcId, ScriptType.Npc, new Dictionary<int, ScriptState> {
        [1] = new ScriptState(1, ScriptStateType.Select, false, null, [new CinematicContent("", NpcTalkButton.SelectableTalk, 0, [], [])]),
        [scriptId] = new ScriptState(scriptId, type, type == ScriptStateType.Script, null, [new CinematicContent("", NpcTalkButton.Close, 1, [], [])]),
    });

    private static ScriptMetadata QuestScript(int questId) => new(questId, ScriptType.Quest, new Dictionary<int, ScriptState> {
        [100] = new ScriptState(100, ScriptStateType.Quest, false, null, [new CinematicContent("", NpcTalkButton.Close, 1, [], [])]),
    });

    private GameSession Start(ScriptConditionTable? conditions = null, ScriptFunctionTable? functions = null) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Present));
        test.SetServerTable(conditions ?? new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new JobConditionTable(new Dictionary<int, JobConditionMetadata>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        if (functions != null) {
            test.SetServerTable(functions);
        }
        GameSession session = test.Start();
        test.TakeSent();
        return session;
    }

    private void OfferQuests() {
        _ = test.Session.QuestMetadata.GetQuests();
        foreach (int id in new[] { NoScriptQuest, ScriptQuest }) {
            QuestMetadata quest = TestGameSession.QuestData(id);
            test.Register(quest with { Basic = quest.Basic with { StartNpc = NpcId } });
        }
        test.Register(QuestScript(ScriptQuest));
    }

    // The lowest quest has no script row: the talk lists and opens the next one (before, the quest talk was null and
    // every quest of the npc was hidden).
    [Test]
    public void TheLowestQuestWithoutAScript_DoesNotHideTheNext() {
        GameSession session = Start();
        OfferQuests();
        Assume.That(session.Quest.GetAvailableQuests(NpcId).Keys, Is.EqualTo(new[] { NoScriptQuest, ScriptQuest }));
        Assert.Multiple(() => {
            Assert.That(NpcTalkUtil.GetInitialScriptType(session, ScriptStateType.Quest, null, NpcId)?.Id, Is.EqualTo(100));
            Assert.That(NpcTalkUtil.TalkableQuests(session, NpcId).Keys, Is.EqualTo(new[] { ScriptQuest }));
        });
    }

    // A quest script's talk takes the conditions stored under its quest id, not the npc's.
    [Test]
    public void AQuestScript_TakesItsQuestsConditions() {
        var questConditions = new Dictionary<int, ScriptConditionMetadata>();
        var npcConditions = new Dictionary<int, ScriptConditionMetadata>();
        GameSession session = Start(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>> {
            [ScriptQuest] = questConditions, [NpcId] = npcConditions,
        }));
        var script = new NpcScriptManager(session, Npc(), QuestScript(ScriptQuest), null, NpcTalkType.Quest);
        Assert.That(typeof(NpcScriptManager).GetField("scriptConditions", Any)!.GetValue(script), Is.SameAs(questConditions));
    }

    // buff="!id" holds only while the talker does not have the buff.
    [Test]
    public void ANegatedBuffCondition_FailsWhileTheBuffIsHeld() {
        GameSession session = Start();
        const int buffId = 70000107;
        var condition = new ScriptConditionMetadata(NpcId, 10, ScriptType.Npc, null!, null!, [], new Dictionary<int, bool>(),
            new Dictionary<int, bool>(), [], new KeyValuePair<int, bool>(buffId, false), default, default, default, false, false);
        Assume.That(condition.ConditionCheck(session), Is.True);
        TriggerTestBase.WithEffect(session.Field!, session.Player, buffId);
        session.Player.Buffs.AddBuff(session.Field!.FieldActor, session.Player, buffId, 1, session.Field.FieldTick);
        Assume.That(session.Player.Buffs.HasBuff(buffId), Is.True);
        Assert.That(condition.ConditionCheck(session), Is.False);
    }

    // NpcTalk 7 for a quest with no script row: Close (s2c mode 0) ends the talk; a Respond (mode 1) left it open.
    [Test]
    public void TheQuestTalkOfAQuestWithoutAScript_Closes() {
        GameSession session = Start();
        OfferQuests();
        session.NpcScript = new NpcScriptManager(session, Npc(), null, null, NpcTalkType.Quest);
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(7);
            writer.WriteInt(NoScriptQuest);
            writer.WriteShort(2);
        }));
        Assert.Multiple(() => {
            Assert.That(session.NpcScript, Is.Null);
            Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).Select(packet => packet[2]),
                Is.EqualTo(new byte[] { 0 }));
        });
    }

    // The quest talk's first page runs its enter function (here a present), as every later page does (Continue).
    [Test]
    public void TheQuestTalksFirstPage_RunsItsEnterFunction() {
        var function = new ScriptFunctionMetadata(ScriptQuest, 100, ScriptType.Quest, 1, false, 0, "", "", "", 0, 0, "", "",
            [new ItemComponent(Present, 1, 1, ItemTag.None)], [], 0, "", "", "", 0, 0, 0, 0, false);
        GameSession session = Start(functions: new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [ScriptQuest] = new() { [100] = new() { [1] = function } },
        }));
        OfferQuests();
        var script = new NpcScriptManager(session, Npc(), QuestScript(ScriptQuest), null, NpcTalkType.Quest);
        session.NpcScript = script;
        Assume.That(script.BeginQuest(), Is.True);
        Assert.That(session.Item.Inventory.Find(Present).Sum(item => item.Amount), Is.EqualTo(1));
    }

    // Entering a talk or dialog from the select list sends Continue (mode 2) before page 0's enter function runs
    // (here a present, mode 3) so the page arrives before the function's packets or a warp.
    [TestCase(false)]
    [TestCase(true)]
    public void SelectEnterTalk_SendsContinueBeforePageZeroFunction(bool dialog) {
        var function = new ScriptFunctionMetadata(NpcId, 10, ScriptType.Npc, 1, false, 0, "", "", "", 0, 0, "", "",
            [new ItemComponent(Present, 1, 1, ItemTag.None)], [], 0, "", "", "", 0, 0, 0, 0, false);
        GameSession session = Start(functions: new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [NpcId] = new() { [10] = new() { [1] = function } },
        }));
        ScriptMetadata script = NpcPickScript(10, dialog ? ScriptStateType.Job : ScriptStateType.Script);
        NpcTalkType talkType = NpcTalkType.Select | (dialog ? NpcTalkType.Dialog : NpcTalkType.Talk);
        session.NpcScript = new NpcScriptManager(session, Npc(), script, script.States[1], talkType);

        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(0);
        }));

        byte[] modes = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).Select(packet => packet[2]).ToArray();
        Assert.That(modes, Is.EqualTo(new byte[] { 2, 3 }));
    }

    // A page-0 warp entered from the select list sends Continue before the field change, not after it.
    [Test]
    public void SelectEnterTalk_PageZeroWarpSendsContinueBeforeFieldChange() {
        var function = new ScriptFunctionMetadata(NpcId, 10, ScriptType.Npc, 1, false, 0, "", "", "", ToMap, 0, "", "",
            [], [], 0, "", "", "", 0, 0, 0, 0, false);
        test = new TestGameSession();
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [NpcId] = new() { [10] = new() { [1] = function } },
        }));
        MapMetadata from = Field(FromMap);
        test.AddMap(from, Field(ToMap));
        GameSession session = test.Start();
        test.EnterMovingOut(from);
        test.TakeSent();
        test.OnSend = packet => {
            if (TestGameSession.Op(packet) != SendOp.NpcTalk) {
                session.NpcScript = null;
            }
        };

        ScriptMetadata script = NpcPickScript();
        session.NpcScript = new NpcScriptManager(session, Npc(), script, script.States[1], NpcTalkType.Select | NpcTalkType.Talk);
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        Assert.DoesNotThrow(() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(0);
        })));

        SendOp[] ops = test.TakeSent().Select(TestGameSession.Op).ToArray();
        Assert.Multiple(() => {
            Assert.That(session.NpcScript, Is.Null);
            Assert.That(Array.IndexOf(ops, SendOp.NpcTalk), Is.GreaterThanOrEqualTo(0));
            Assert.That(ops.Last(), Is.Not.EqualTo(SendOp.NpcTalk));
        });
    }

    // NpcTalk 9 (alliance officer's talk): sends AllianceTalk (mode 9) before page 0's enter function, and does not
    // throw when that function leaves the field (clearing session.NpcScript).
    [TestCase(false)]
    [TestCase(true)]
    public void AllianceTalk_SendsPageBeforePageZeroFunctionAndSurvivesWarp(bool warp) {
        var function = new ScriptFunctionMetadata(NpcId, 10, ScriptType.Npc, 1, false, 0, "", "", "", warp ? ToMap : 0, 0, "", "",
            warp ? [] : [new ItemComponent(Present, 1, 1, ItemTag.None)], [], 0, "", "", "", 0, 0, 0, 0, false);
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Present));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [NpcId] = new() { [10] = new() { [1] = function } },
        }));
        MapMetadata from = Field(FromMap);
        test.AddMap(from, Field(ToMap));
        GameSession session = test.Start();
        if (warp) {
            test.EnterMovingOut(from);
            test.OnSend = packet => {
                if (TestGameSession.Op(packet) != SendOp.NpcTalk) {
                    session.NpcScript = null;
                }
            };
        }
        test.TakeSent();

        ScriptMetadata script = NpcPickScript();
        session.NpcScript = new NpcScriptManager(session, Npc(101), script, null, NpcTalkType.Dialog);
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        Assert.DoesNotThrow(() => handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(9))));

        List<byte[]> sent = test.TakeSent();
        byte[] talkModes = sent.Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).Select(packet => packet[2]).ToArray();
        if (warp) {
            SendOp[] ops = sent.Select(TestGameSession.Op).ToArray();
            Assert.Multiple(() => {
                Assert.That(session.NpcScript, Is.Null);
                Assert.That(talkModes, Is.EqualTo(new byte[] { 9 }));
                Assert.That(ops.Last(), Is.Not.EqualTo(SendOp.NpcTalk));
            });
        } else {
            Assert.That(talkModes, Is.EqualTo(new byte[] { 9, 3 }));
        }
    }

    // NpcTalk 8 mode 0 (alliance quest start talk): if page 0's enter function warps and clears session.NpcScript,
    // the handler must not re-assign the stale officer talk afterward.
    [Test]
    public void AllianceQuestStart_PageZeroWarpLeavesNoStaleOfficerScript() {
        var function = new ScriptFunctionMetadata(ScriptQuest, 100, ScriptType.Quest, 1, false, 0, "", "", "", ToMap, 0, "", "",
            [], [], 0, "", "", "", 0, 0, 0, 0, false);
        test = new TestGameSession();
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType> { [101] = AllianceType.KritiasMapleAlliance }));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [ScriptQuest] = new() { [100] = new() { [1] = function } },
        }));
        MapMetadata from = Field(FromMap);
        test.AddMap(from, Field(ToMap));
        GameSession session = test.Start();
        test.EnterMovingOut(from);
        _ = session.QuestMetadata.GetQuests();
        QuestMetadata quest = TestGameSession.QuestData(ScriptQuest, QuestType.AllianceQuest);
        test.Register(quest with { Basic = quest.Basic with { Alliance = AllianceType.KritiasMapleAlliance } });
        test.Register(QuestScript(ScriptQuest));
        test.TakeSent();
        test.OnSend = packet => {
            if (TestGameSession.Op(packet) != SendOp.NpcTalk) {
                session.NpcScript = null;
            }
        };

        session.NpcScript = new NpcScriptManager(session, Npc(101), null, null, NpcTalkType.Dialog);
        NpcTalkHandler.HandleAllianceQuest(session, ScriptQuest, 0);

        byte[] talkModes = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).Select(packet => packet[2]).ToArray();
        Assert.Multiple(() => {
            Assert.That(talkModes, Is.EqualTo(new byte[] { 8 }));
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    // An event quest held from a prior run of its active term (HeldFromAnotherTerm) gets its start talk (state 100)
    // and is listed by TalkableQuests; one completed during the current run has no start talk.
    [KmsClientOnly] // term tags: the global client reads a QuestTag event instead
    [Test]
    public void EventQuestHeldFromAnotherTerm_GetsItsStartTalk() {
        const string termTag = "202612_TermTest";
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        test = new TestGameSession();
        test.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> {
            [1] = new(1, termTag, now - 3600, now + 3600),
        }));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        GameSession session = test.Start();
        _ = session.QuestMetadata.GetQuests();

        QuestMetadata metadata = TestGameSession.QuestData(ScriptQuest, QuestType.EventQuest);
        metadata = metadata with { Basic = metadata.Basic with { StartNpc = NpcId, EventTag = termTag } };
        test.Register(metadata);
        ScriptMetadata script = QuestScript(ScriptQuest);
        test.Register(script);

        Quest held = test.StartQuest(metadata);
        held.State = QuestState.Completed;
        held.StartTime = now - 7200; // prior run of the term
        Assume.That(session.Quest.HeldFromAnotherTerm(held), Is.True);

        Assert.Multiple(() => {
            Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, NpcId)?.Id, Is.EqualTo(100));
            Assert.That(NpcTalkUtil.TalkableQuests(session, NpcId).Keys, Is.EqualTo(new[] { ScriptQuest }));
        });

        held.StartTime = now - 100; // completed in the current run
        Assume.That(session.Quest.HeldFromAnotherTerm(held), Is.False);
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, NpcId), Is.Null);
    }

    // BeginTalk computes TalkableQuests once per talk and passes it to both the initial quest state lookup and
    // NpcScriptManager (avoiding three redundant TalkableQuests scans per talk).
    [Test]
    public void BeginTalk_ComputesTalkableQuestsOnce() {
        GameSession session = Start();
        OfferQuests();
        NpcTalkHandler.BeginTalk(session, Npc());

        string source = System.IO.File.ReadAllText(Path.Combine(RepositoryRoot(), "Maple2.Server.Game", "PacketHandlers", "NpcTalkHandler.cs"));
        int start = source.IndexOf("public static void BeginTalk(", StringComparison.Ordinal);
        int end = source.IndexOf("private void HandleContinue(", start, StringComparison.Ordinal);
        string body = source[start..end];

        var passed = new SortedDictionary<int, QuestMetadata>();
        var reused = new NpcScriptManager(session, Npc(), null, null, NpcTalkType.Quest, passed);

        Assert.Multiple(() => {
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(100));
            Assert.That(session.NpcScript?.Quests.Keys, Is.EqualTo(new[] { ScriptQuest }));
            Assert.That(reused.Quests, Is.SameAs(passed));
            Assert.That(body, Does.Not.Contain("ScriptStateType.Quest"));
            Assert.That(body, Does.Contain("NpcTalkUtil.FirstQuestScriptState(session, talkableQuests"));
            Assert.That(body, Does.Contain("new NpcScriptManager(session, npc, metadata, selectedState, talkType, talkableQuests)"));
        });
    }

    private static string RepositoryRoot() {
        DirectoryInfo? directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "Maple2.File.Ingest"))) {
            directory = directory.Parent;
        }
        return directory?.FullName ?? throw new InvalidOperationException("repository root not found");
    }
}
