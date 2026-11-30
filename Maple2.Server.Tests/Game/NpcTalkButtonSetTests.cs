using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The button set of a page, as the client's GetTalkButtonSet picks it (talkscript.cpp:866-909): a select talk is
// always 5, before the page's buttonSet and whether it is the last page; a job talk of an npc of kind 84 (sell UGC map) is 15, of kind 87 is 2; a page with a choice shows the
// choice list (9) unless the talk is a select talk. A choice whose goto names no script of the npc is dropped when
// the client loads the script (scriptcontent.cpp:301-333), so a page whose only choice is dead has none and is a
// plain page (Next, or Close on the last page).
// The npc and script ids are made up.
public class NpcTalkButtonSetTests {
    private const int NpcId = 11000001;

    private static CinematicContent Page(params CinematicDistractor[] choices) =>
        new("", NpcTalkButton.None, 0, choices, []);

    private static CinematicDistractor Choice(params int[] gotoIds) => new(gotoIds, []);

    // Talks the state `start` (script 10 of the npc, with the states `others`) and sends the talk to its second page
    // (Continue(0)), which is the page whose button the test reads.
    private static (NpcScriptManager Talk, TestGameSession Test) Talk(int kind, NpcTalkType type, ScriptState start,
                                                                       params ScriptState[] others) {
        var test = new TestGameSession();
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        test.SetServerTable(new JobConditionTable(new Dictionary<int, JobConditionMetadata>()));
        GameSession session = test.Start();

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, kind, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(NpcId, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));

        var states = others.Append(start).ToDictionary(state => state.Id);
        var script = new ScriptMetadata(NpcId, ScriptType.Npc, states);
        session.NpcScript = new NpcScriptManager(session, npc, script, start, type);
        test.TakeSent();
        return (session.NpcScript, test);
    }

    private static ScriptState State(int id, ScriptStateType type, params CinematicContent[] pages) =>
        new(id, type, false, null, pages, null);

    [TestCase(84, NpcTalkButton.SellUgcMap)]
    [TestCase(87, NpcTalkButton.Stop)]
    [TestCase(80, NpcTalkButton.ChangeJob)]
    [TestCase(81, NpcTalkButton.PenaltyResolve)]
    [TestCase(82, NpcTalkButton.TakeBoat)]
    [TestCase(501, NpcTalkButton.Roulette)]
    [TestCase(34, NpcTalkButton.SelectableBeauty)]
    [TestCase(20, NpcTalkButton.Close)]
    public void TheLastPageOfAJobTalk_HasTheButtonOfTheNpcsKind(int kind, NpcTalkButton expected) {
        (NpcScriptManager talk, _) = Talk(kind, NpcTalkType.Dialog, State(10, ScriptStateType.Job, Page(), Page()));
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.Button, Is.EqualTo(expected));
    }

    // A select talk is button 5 whatever the page holds: its choices are not the choice list.
    [Test]
    public void ASelectPageWithChoices_IsTheSelectButton() {
        (NpcScriptManager talk, _) = Talk(20, NpcTalkType.Select,
            State(10, ScriptStateType.Select, Page(), Page(Choice(11))),
            State(11, ScriptStateType.Script, Page()));
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.Button, Is.EqualTo(NpcTalkButton.SelectableTalk));
    }

    // A select state of more pages than one (11000410 in the KR and NA data): every page is 5, not Next.
    [Test]
    public void ASelectPageThatIsNotTheLast_IsTheSelectButton() {
        (NpcScriptManager talk, _) = Talk(20, NpcTalkType.Select, State(10, ScriptStateType.Select, Page(), Page(), Page()));
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.Index, Is.EqualTo(1));
        Assert.That(talk.Button, Is.EqualTo(NpcTalkButton.SelectableTalk));
    }

    // The select check comes before the page's buttonSet (talkscript.cpp:878 before :880).
    [Test]
    public void ASelectPageWithAButtonSet_IsTheSelectButton() {
        (NpcScriptManager talk, _) = Talk(20, NpcTalkType.Select,
            State(10, ScriptStateType.Select, Page(), new CinematicContent("", NpcTalkButton.Close, 0, [], [])));
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.Button, Is.EqualTo(NpcTalkButton.SelectableTalk));
    }

    [Test]
    public void ATalkPageWithChoices_IsTheChoiceButton() {
        (NpcScriptManager talk, _) = Talk(20, NpcTalkType.Talk,
            State(10, ScriptStateType.Script, Page(), Page(Choice(11))),
            State(11, ScriptStateType.Script, Page()));
        Assert.That(talk.Continue(0), Is.True);
        Assert.That(talk.Button, Is.EqualTo(NpcTalkButton.SelectableDistractor));
    }
}
