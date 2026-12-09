using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// An npc whose script has only its select state (0) and that has no shop, no quest and no window of its kind (KR
// 11001612 among them) answered the talk with flags 0. The client finds no page for that (UITalkManager::FindTalkScript)
// and has no window for the npc, so the click opened nothing. The talk is now the select page (flag 8), as the client
// shows it with its close button. With a shop, a quest or a window the answer is as before: retail sends Quest alone for
// such an npc with a quest, and Dialog alone for a bank npc. The npc and quest ids are made up.
public class NpcTalkSelectOnlyTests {
    private const int Npc = 11900006, QuestId = 10900002;

    private static void SelectOnlyScript(TestGameSession test) {
        test.Register(new ScriptMetadata(Npc, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [0] = new(0, ScriptStateType.Select, false, null, [new CinematicContent("", NpcTalkButton.None, 0, [], [])]),
        }));
    }

    // The NpcTalk packets the talk sent: the command, and the flags of a Respond (0 for a Close, which has none).
    private static List<(byte Command, byte Flags)> Responds(TestGameSession test) =>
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
