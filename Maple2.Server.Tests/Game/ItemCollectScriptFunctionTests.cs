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
}
