using System.Collections.Generic;
using System.Linq;
using System.Numerics;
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
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A quest an npc offers or completes is played for any npc kind: UITalkManager::OnTalkPacket mode 1 plays the script
// the server sends (client/ms2/uitalkcinematic.cpp:973 -> :1456), and the npc's own window (CNpc::GetTalkUiId, the
// fame npcs' alliance dialog among them) opens only when the talk has no script. The sky fortress, kritias and
// humanitas npcs (kinds 100-108) used to get the window alone, so the quest they start or complete was never offered.
// The npc and quest ids are made up.
public class NpcTalkQuestKindTests {
    private const int Npc = 11900005, QuestId = 10900001, ObjectId = 71;

    // A session with one npc of the given kind in its field; `shopId` is the npc's shop.
    public static (TestGameSession Test, GameSession Session, FieldNpc Npc) Start(int npcId, int kind, int shopId = 0, QuestMaskNpcTable.Mask? mask = null) {
        var test = new TestGameSession();
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        test.SetServerTable(new JobConditionTable(new Dictionary<int, JobConditionMetadata>()));
        // The shop id names a beauty shop, which the client opens itself, so no shop is loaded for it.
        test.SetServerTable(new BeautyShopTable(shopId > 0 ? new Dictionary<int, BeautyShopMetadata> { [shopId] = null! } : new Dictionary<int, BeautyShopMetadata>()));
        GameSession session = test.Start();
        // The npc's quest mask in the field the session starts in, when the test gives one.
        var masks = new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>();
        if (mask != null) {
            masks[session.Field!.MapId] = new Dictionary<int, QuestMaskNpcTable.Mask> { [npcId] = mask };
        }
        test.SetTable(new QuestMaskNpcTable(masks));
        session.QuestMetadata.GetQuests(); // loads the quest cache first: the first load keeps only the stored quests
        session.Player.Position = Vector3.Zero;
        test.TakeSent();

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, kind, shopId, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(npcId, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));
        typeof(Actor<Npc>).GetField("<Transform>k__BackingField", any)!.SetValue(npc, new Transform());
        typeof(FieldNpc).GetField(nameof(FieldNpc.SpawnAnimation), any)!.SetValue(npc, "spawn");
        session.Field!.Npcs[ObjectId] = npc;
        return (test, session, npc);
    }

    // The quest's script has a page on every state the talk can be on (start, in progress, can complete).
    private static ScriptMetadata QuestScript(int questId) {
        var states = new[] { 100, 200, 300 }.Select(id =>
            new ScriptState(id, ScriptStateType.Quest, false, null, [new CinematicContent("", NpcTalkButton.None, 0, [], [])]));
        return new ScriptMetadata(questId, ScriptType.Quest, states.ToDictionary(state => state.Id));
    }

    // Registers the quest and its script; `held` puts the quest in the player's list in that state (a quest to complete).
    public static void Offer(TestGameSession test, GameSession session, QuestMetadata quest, QuestState? held) {
        test.Register(quest);
        test.Register(QuestScript(quest.Id));
        if (held is { } state) {
            var held2 = (Dictionary<int, Quest>) typeof(QuestManager).GetField("characterValues", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(session.Quest)!;
            held2[quest.Id] = new Quest(quest) { State = state };
        }
    }

    public static QuestMetadata Quest(int questId, int startNpc, int completeNpc) {
        QuestMetadata data = TestGameSession.QuestData(questId);
        return data with { Basic = data.Basic with { StartNpc = startNpc, CompleteNpc = completeNpc } };
    }

    // The talk the player's click starts, as the handler runs it.
    public static void Talk(GameSession session, FieldNpc npc) {
        NpcTalkHandler.BeginTalk(session, npc);
    }

    [TestCase(100)]
    [TestCase(104)]
    [TestCase(105)]
    [TestCase(107)]
    [TestCase(108)]
    public void ANpcOfKind100To108_OffersItsQuest(int kind) {
        (TestGameSession test, GameSession session, FieldNpc npc) = Start(Npc, kind);
        Offer(test, session, Quest(QuestId, Npc, 0), null);
        Talk(session, npc);
        Assert.Multiple(() => {
            Assert.That(session.NpcScript?.State?.Type, Is.EqualTo(ScriptStateType.Quest));
            Assert.That(session.NpcScript?.TalkType, Is.EqualTo(NpcTalkType.Quest));
        });
    }

    [TestCase(103)]
    [TestCase(105)]
    [TestCase(108)]
    public void ANpcOfKind100To108_CompletesItsQuest(int kind) {
        (TestGameSession test, GameSession session, FieldNpc npc) = Start(Npc, kind);
        Offer(test, session, Quest(QuestId, 0, Npc), QuestState.Started);
        Talk(session, npc);
        Assert.That(session.NpcScript?.State?.Type, Is.EqualTo(ScriptStateType.Quest));
    }

    // A fame npc with a shop and a quest: the quest is played, as for an npc of any other kind with a shop.
    [Test]
    public void ANpcOfKind105WithAShop_StillOffersItsQuest() {
        (TestGameSession test, GameSession session, FieldNpc npc) = Start(Npc, 105, shopId: 255);
        Offer(test, session, Quest(QuestId, Npc, 0), null);
        Talk(session, npc);
        Assert.That(session.NpcScript?.State?.Type, Is.EqualTo(ScriptStateType.Quest));
    }

    // Every kind 100-108 npc of the KR and NA data has a shop, a select state (0) and a pick script (10): its npc
    // script here, with the shop named as a beauty shop so no shop is loaded.
    private static void AllianceNpcScript(TestGameSession test) {
        var page = new CinematicContent[] { new("", NpcTalkButton.None, 0, [], []) };
        test.Register(new ScriptMetadata(Npc, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [0] = new(0, ScriptStateType.Select, false, null, page),
            [10] = new(10, ScriptStateType.Script, true, null, page),
        }));
    }

    // With a quest the talk is the select list (quest, window, talk) on the select state, as for any npc with a shop.
    // Its window entry (the pick after the quests) answers Dialog with no script, which opens the npc's window on the
    // client (UITalkManager::FindTalkScript flag 1 finds no job talk, ShowCurrentPage opens GetTalkUiId's 0x4f50);
    // the pick script there played the npc's chat instead, and the window could not be opened while a quest was listed.
    [Test]
    public void AnAllianceNpcWithAQuest_ListsItAndItsWindowEntryOpensTheWindow() {
        (TestGameSession test, GameSession session, FieldNpc npc) = Start(Npc, 105, shopId: 255);
        AllianceNpcScript(test);
        Offer(test, session, Quest(QuestId, Npc, 0), null);
        Talk(session, npc);
        NpcScriptManager? list = session.NpcScript;
        Assert.Multiple(() => {
            Assert.That(list?.TalkType, Is.EqualTo(NpcTalkType.Select | NpcTalkType.Quest | NpcTalkType.Dialog | NpcTalkType.Talk));
            Assert.That(list?.State?.Id, Is.EqualTo(0));
        });
        test.TakeSent();

        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(1); // one quest, then the window
        }));
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).ToList();
        Assert.Multiple(() => {
            Assert.That(session.NpcScript?.TalkType, Is.EqualTo(NpcTalkType.Dialog));
            Assert.That(session.NpcScript?.State, Is.Null);
            Assert.That(sent.Select(packet => (packet[2], packet[3])), Is.EqualTo(new[] { ((byte) 2, (byte) NpcTalkType.Dialog) }));
        });
    }

    // With no quest the same npc answers with its window on the select state (flags Dialog), as before.
    [Test]
    public void AnAllianceNpcWithNoQuest_AnswersWithItsWindowOnTheSelectState() {
        (TestGameSession test, GameSession session, FieldNpc npc) = Start(Npc, 105, shopId: 255);
        AllianceNpcScript(test);
        Talk(session, npc);
        Assert.Multiple(() => {
            Assert.That(session.NpcScript?.TalkType, Is.EqualTo(NpcTalkType.Dialog));
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(0));
        });
    }

    // With no quest the npc answers with its own window (flags Dialog, no script), as before.
    [Test]
    public void ANpcOfKind105WithNoQuest_AnswersWithItsWindow() {
        (TestGameSession test, GameSession session, FieldNpc npc) = Start(Npc, 105);
        Talk(session, npc);
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).ToList();
        Assert.Multiple(() => {
            Assert.That(session.NpcScript, Is.Null);
            Assert.That(sent, Has.Count.EqualTo(1));
        });
    }
}
