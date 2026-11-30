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

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A choice whose goto names none of the script's ids is dropped when the client loads the script
// (CCinematicContent::vfunc_3 for an npc, vfunc_4 for a quest; scriptcontent.cpp:301-365). The client shows the
// choices left and sends an index into them, and a page with none left is a plain page. In the KR and NA data one npc
// page has such a choice: the first of the two pages of a script, whose one choice goes to a script that does not
// exist, so that page is a Next page (ADeadChoiceOnAMiddlePage_IsANextPage). Only <script> pages are filtered: the
// client runs the filter over the npc's talk list, which holds no <select> or <job> (talkscript.cpp:735-803).
// The npc, quest and script ids are made up.
public class NpcTalkDeadChoiceTests {
    private const int NpcId = 11900003;

    private TestGameSession test = null!;

    private static CinematicContent Page(params CinematicDistractor[] choices) => new("", NpcTalkButton.None, 0, choices, []);

    private static ScriptState State(int id, ScriptStateType type, params CinematicContent[] pages) => new(id, type, false, null, pages);

    // A talk on the first state of `states`, on its first page.
    private GameSession Start(ScriptType type, params ScriptState[] states) {
        test = new TestGameSession();
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new JobConditionTable(new Dictionary<int, JobConditionMetadata>()));
        GameSession session = test.Start();

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(NpcId, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));

        var script = new ScriptMetadata(NpcId, type, states.ToDictionary(state => state.Id));
        session.NpcScript = new NpcScriptManager(session, npc, script, states[0], NpcTalkType.Talk);
        test.TakeSent();
        return session;
    }

    private List<byte[]> Pick(GameSession session, int pick) {
        var handler = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        Assert.DoesNotThrow(() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(pick);
        })));
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.NpcTalk).ToList();
    }

    private static CinematicDistractor Dead => new([99], []);
    private static CinematicDistractor To(int id) => new([id], []);

    // A last page whose only choice goes to a script the npc does not have: the client shows no choice and a Close
    // button; a pick (the client sends 0) closes the talk.
    [Test]
    public void APageWhoseOnlyChoiceIsDead_IsAPlainClosingPage() {
        GameSession session = Start(ScriptType.Npc, State(10, ScriptStateType.Script, Page(), Page(Dead)));
        NpcScriptManager talk = session.NpcScript!;
        Assert.That(talk.Continue(0), Is.True);
        test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(talk.Button, Is.EqualTo(NpcTalkButton.Close));
            Assert.That(talk.HasPick(0), Is.True);
        });
        List<byte[]> sent = Pick(session, 0);
        Assert.Multiple(() => {
            Assert.That(sent.Select(packet => packet[2]), Is.EqualTo(new byte[] { 0 })); // one NpcTalk, mode 0 (Close)
            Assert.That(session.NpcScript, Is.Null);
        });
    }

    // A dead choice on a page that is not the last: the page is a Next page and goes on to the next page.
    [Test]
    public void ADeadChoiceOnAMiddlePage_IsANextPage() {
        GameSession session = Start(ScriptType.Npc, State(10, ScriptStateType.Script, Page(Dead), Page()));
        NpcScriptManager talk = session.NpcScript!;
        Assert.That(talk.Continue(0), Is.True);
        Assert.Multiple(() => {
            Assert.That(talk.Index, Is.EqualTo(1));
            Assert.That(talk.State!.Id, Is.EqualTo(10));
        });
    }

    // The pick is an index into the choices the client shows: with the dead choice first, pick 0 is the live one.
    [Test]
    public void ThePickIndexesTheChoicesLeft() {
        GameSession session = Start(ScriptType.Npc, State(10, ScriptStateType.Script, Page(Dead, To(11))), State(11, ScriptStateType.Script, Page()));
        NpcScriptManager talk = session.NpcScript!;
        Assert.Multiple(() => {
            Assert.That(talk.HasPick(0), Is.True);
            Assert.That(talk.HasPick(1), Is.False);
        });
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.State!.Id, Is.EqualTo(11));
    }

    // A choice with no goto stays (the client keeps an empty list); so does one whose list names one script it has.
    [Test]
    public void AChoiceWithoutAGotoOrWithOneKnownScript_Stays() {
        GameSession session = Start(ScriptType.Npc,
            State(10, ScriptStateType.Script, Page(new CinematicDistractor([], [11]), new CinematicDistractor([99, 11], []), Dead)),
            State(11, ScriptStateType.Script, Page()));
        Assert.Multiple(() => {
            Assert.That(session.NpcScript!.HasPick(1), Is.True);
            Assert.That(session.NpcScript!.HasPick(2), Is.False);
        });
    }

    // An npc's job and select states are not its <script> elements, so a goto to one is dead.
    [Test]
    public void AnNpcChoiceToAJobState_IsDead() {
        GameSession session = Start(ScriptType.Npc, State(10, ScriptStateType.Script, Page(To(20), To(11))),
            State(11, ScriptStateType.Script, Page()), State(20, ScriptStateType.Job, Page()));
        Assert.That(session.NpcScript!.HasPick(1), Is.False);
    }

    // A job page is not in the client's talk list, so its choice stays: the beauty npcs' job page (one page, one choice
    // to the select state 0) goes back to the select state on the pick, as before the filter.
    [Test]
    public void AJobPageChoiceToTheSelectState_Stays() {
        GameSession session = Start(ScriptType.Npc, State(1, ScriptStateType.Job, Page(To(0))), State(0, ScriptStateType.Select, Page()));
        NpcScriptManager talk = session.NpcScript!;
        Assert.Multiple(() => {
            Assert.That(talk.HasPick(0), Is.True);
            Assert.That(talk.HasPick(1), Is.False);
        });
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.State!.Id, Is.EqualTo(0));
    }

    // A quest script is filtered by the quest's own script ids (vfunc_4).
    [Test]
    public void AQuestChoiceToNoQuestScript_IsDropped() {
        GameSession session = Start(ScriptType.Quest, State(100, ScriptStateType.Quest, Page(Dead, To(101))), State(101, ScriptStateType.Quest, Page()));
        NpcScriptManager talk = session.NpcScript!;
        Assert.That(talk.HasPick(1), Is.False);
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.State!.Id, Is.EqualTo(101));
    }
}
