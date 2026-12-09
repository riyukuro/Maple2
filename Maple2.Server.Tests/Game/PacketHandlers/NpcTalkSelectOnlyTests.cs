using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// An npc whose only page for the player is its select state (0): no shop, quest or window of its kind, and no job or
// pick script the player meets, either none in its script (KR 11001612 among them) or all of them failing their
// conditions. The talk answered flags 0. The client sets its talking state first and then finds no page for that
// (UITalkManager, client/ms2/uitalkcinematic.cpp:1456, FindTalkScript :1945) and has no window for the npc, so the click
// opened nothing and no npc could be talked to until a close. The talk is now the select page (flag 8), which the client
// shows with its close button and no picks. With a shop, a quest or a window the answer is as before: the original
// server sends Quest alone for such an npc with a quest, and Dialog alone for a bank npc. The npc and quest ids are made
// up.
public class NpcTalkSelectOnlyTests {
    private const int Npc = 11900006, QuestId = 10900002, PickScript = 10;

    private static void SelectOnlyScript(TestGameSession test) {
        test.Register(new ScriptMetadata(Npc, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [0] = new(0, ScriptStateType.Select, false, null, [new CinematicContent("", NpcTalkButton.None, 0, [], [])]),
        }));
    }

    // The select state and a pick script whose condition is a quest the player has not completed.
    private static void FailedPickScript(TestGameSession test) {
        var content = new CinematicContent[] { new("", NpcTalkButton.None, 0, [], []) };
        test.Register(new ScriptMetadata(Npc, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [0] = new(0, ScriptStateType.Select, false, null, content),
            [PickScript] = new(PickScript, ScriptStateType.Script, true, null, content),
        }));
        var condition = new ScriptConditionMetadata(Npc, PickScript, ScriptType.Npc, null!, null!, [], new Dictionary<int, bool>(),
            new Dictionary<int, bool> { [QuestId] = true }, [], default, default, default, default, false, false);
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>> {
            [Npc] = new() { [PickScript] = condition },
        }));
    }

    // A c2s NpcTalk of the given mode (0 the close button, 2 a pick).
    private static void Send(TestGameSession test, GameSession session, byte mode, int? pick = null) {
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(mode);
            if (pick is { } value) {
                writer.WriteInt(value);
            }
        }));
    }

    // The NpcTalk packets the talk sent: the command, and the flags of a Respond (0 for a Close, which has none).
    internal static List<(byte Command, byte Flags)> Responds(TestGameSession test) =>
        test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk)
            .Select(packet => (packet[2], packet.Length > 7 ? packet[7] : (byte) 0)).ToList();

    [Test]
    public void ASelectOnlyNpc_AnswersWithItsSelectPage() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 0);
        SelectOnlyScript(test);
        NpcTalkQuestKindTests.Talk(session, npc);
        Assert.Multiple(() => {
            Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 1, (byte) NpcTalkType.Select) }));
            Assert.That(session.NpcScript?.TalkType, Is.EqualTo(NpcTalkType.Select));
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(0));
        });
    }

    // Every pick script fails its condition: the select page is again the only page.
    [Test]
    public void ANpcWhosePickScriptsAllFail_AnswersWithItsSelectPage() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 0);
        FailedPickScript(test);
        NpcTalkQuestKindTests.Talk(session, npc);
        Assert.Multiple(() => {
            Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 1, (byte) NpcTalkType.Select) }));
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(0));
        });
    }

    // The page's close button ends the talk, and the npc can be talked to again.
    [Test]
    public void ASelectOnlyPage_ClosesAndLeavesNoTalk() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 0);
        SelectOnlyScript(test);
        NpcTalkQuestKindTests.Talk(session, npc);
        test.TakeSent();
        Send(test, session, 0);
        Assert.That(session.NpcScript, Is.Null);
        test.TakeSent();
        NpcTalkQuestKindTests.Talk(session, npc);
        Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 1, (byte) NpcTalkType.Select) }));
    }

    // A pick of no choice (-1) on the select page closes the talk.
    [Test]
    public void ANegativePickOnASelectOnlyPage_Closes() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 0);
        SelectOnlyScript(test);
        NpcTalkQuestKindTests.Talk(session, npc);
        test.TakeSent();
        Send(test, session, 2, -1);
        Assert.Multiple(() => {
            Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 0, (byte) 0) }));
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    [Test]
    public void ASelectOnlyNpcWithAQuest_AnswersWithTheQuestAlone() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 0);
        SelectOnlyScript(test);
        NpcTalkQuestKindTests.Offer(test, session, NpcTalkQuestKindTests.Quest(QuestId, Npc, 0), null);
        NpcTalkQuestKindTests.Talk(session, npc);
        Assert.Multiple(() => {
            Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 1, (byte) NpcTalkType.Quest) }));
            Assert.That(session.NpcScript?.State?.Type, Is.EqualTo(ScriptStateType.Quest));
        });
    }

    [Test]
    public void ASelectOnlyBankNpc_AnswersWithItsWindow() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 2);
        SelectOnlyScript(test);
        NpcTalkQuestKindTests.Talk(session, npc);
        Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 1, (byte) NpcTalkType.Dialog) }));
    }

    // With no script at all the talk still closes.
    [Test]
    public void ANpcWithNoScript_StillCloses() {
        (TestGameSession test, GameSession session, FieldNpc npc) = NpcTalkQuestKindTests.Start(Npc, 0);
        NpcTalkQuestKindTests.Talk(session, npc);
        Assert.Multiple(() => {
            Assert.That(Responds(test), Is.EqualTo(new[] { ((byte) 0, (byte) 0) }));
            Assert.That(session.NpcScript, Is.Null);
        });
    }
}
