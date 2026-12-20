using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// item_collect_script_function (the client's condition 11, conditionutil.cpp:553): the items an npc script function
// takes count, by item. KR Live trophy 22200019 counts the 30000181 that npc 11000327 takes by its scripts 41-43.
public class ItemCollectScriptFunctionTests {
    [Test]
    public void Condition_MatchesTheHandedInItem() {
        GameSession session = new TestGameSession().Start();
        var condition = new ConditionMetadata(ConditionType.item_collect_script_function, 1000,
            new ConditionMetadata.Parameters(Integers: [30000181]), null);
        Assert.Multiple(() => {
            Assert.That(condition.Check(session, codeLong: 30000181), Is.True);
            Assert.That(condition.Check(session, codeLong: 30000182), Is.False);
        });
    }

    [Test]
    public void HandedInItems_AreTheCollectedItemsButMesos() {
        ItemComponent[] collect = [new(30000181, 1, 100, ItemTag.None), new(90000001, 1, 10000, ItemTag.None), new(30000182, 1, 0, ItemTag.None)];
        Assert.That(NpcScriptManager.HandedInItems(collect).ToArray(), Is.EqualTo(new[] { (30000181, 100) }));
    }

    // One hand-in of 100 fragments (npc 11000327's script 43) counts 100, not 1.
    [Test]
    public void HandInConditions_CountTheAmountHandedIn() {
        ItemComponent[] collect = [new(30000181, 1, 100, ItemTag.None), new(90000001, 1, 10000, ItemTag.None)];
        Assert.That(NpcScriptManager.HandInConditions(collect).ToArray(),
            Is.EqualTo(new[] { (ConditionType.item_collect_script_function, 100L, 30000181L) }));
    }

    // The whole talk: npc 11000327's script 43 takes 100 fragments, and 22200019 (goals 1, 10, 100, 300) counts 100 and
    // finishes grades 1 to 3 at once. Before, the count was not raised; counted as one hand-in it would stand at 1.
    [Test]
    public void AHandInOf100_Counts100() {
        const int npc = 11000327, fragment = 30000181, trophy = 22200019;
        var test = new TestGameSession();
        test.AddAchievement(TestGameSession.Trophy(trophy, ConditionType.item_collect_script_function, [1, 10, 100, 300], codes: [fragment]));
        test.Store(TestGameSession.Metadata(fragment), 100);
        var function = new ScriptFunctionMetadata(npc, 43, ScriptType.Npc, 1, false, 0, "", "", "", 0, 0, "", "", [],
            [new ItemComponent(fragment, -1, 100, ItemTag.None)], 0, "", "", "", 0, 0, 0, 0, false);
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>> {
            [npc] = new() { [43] = new() { [1] = function } },
        }));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000062));

        var state = new ScriptState(43, ScriptStateType.Script, false, null, [new CinematicContent("", NpcTalkButton.Close, 1, [], [])]);
        var script = new ScriptMetadata(npc, ScriptType.Npc, new Dictionary<int, ScriptState> { [43] = state });
        session.NpcScript = new NpcScriptManager(session, null, script, state, NpcTalkType.Talk);
        session.NpcScript.ProcessScriptFunction();

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(fragment).Sum(item => item.Amount), Is.Zero);
            Assert.That(session.Achievement.TryGetAchievement(trophy, out Achievement? achievement), Is.True);
            Assert.That(achievement?.Counter, Is.EqualTo(100));
            Assert.That(achievement?.Grades.Keys, Is.EquivalentTo(new[] { 1, 2, 3 }), "grades 1 to 3 done, 300 not");
        });
    }
}
