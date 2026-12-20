using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// survival_rank_with_kill: the code is the rank at most, the target the kills at most. Every row writes target="0",
// which the client's reader drops (conditionutil.cpp:336-339), so the ingested row has no target and means no kills
// (KR Live 21300058 "Keeping a Low Profile": 5th or better, nobody defeated).
public class SurvivalRankWithKillTests {
    [Test]
    public void NoTarget_IsNoKills() {
        GameSession session = new TestGameSession().Start();
        var condition = new ConditionMetadata(ConditionType.survival_rank_with_kill, 1, new ConditionMetadata.Parameters(Integers: [5]), null);
        Assert.Multiple(() => {
            Assert.That(condition.Check(session, codeLong: 5, targetLong: 0), Is.True);
            Assert.That(condition.Check(session, codeLong: 3, targetLong: 0), Is.True);
            Assert.That(condition.Check(session, codeLong: 5, targetLong: 1), Is.False);
            Assert.That(condition.Check(session, codeLong: 6, targetLong: 0), Is.False);
        });
    }
}
