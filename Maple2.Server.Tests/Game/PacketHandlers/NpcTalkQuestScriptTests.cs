using System.Collections.Generic;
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

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A quest talk: its own script conditions (questScriptCondition, keyed by the quest id), the quests an npc's talk lists
// (only those with a talk for their state; the client opens the first listed one's talk when it shows no pick menu,
// UITalkManager::FindTalkScript, uitalkcinematic.cpp:1953-1956), a negated buff condition, the close for a quest with
// no script (NpcTalk 7) and the first page's enter function. The npc, quest and item ids are made up.
public class NpcTalkQuestScriptTests {
    private const int NpcId = 11900003, NoScriptQuest = 10000011, ScriptQuest = 10000012, Present = 30000145;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;

    private static FieldNpc Npc() {
        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(NpcId, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", Any)!.SetValue(npc, new Npc(metadata, null));
        return npc;
    }

    private static ScriptMetadata QuestScript(int questId) => new(questId, ScriptType.Quest, new Dictionary<int, ScriptState> {
        [100] = new ScriptState(100, ScriptStateType.Quest, false, null, [new CinematicContent("", NpcTalkButton.Close, 1, [], [])]),
    });

    private GameSession Start(ScriptConditionTable? conditions = null, ScriptFunctionTable? functions = null) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(Present));
        test.SetServerTable(conditions ?? new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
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
}
