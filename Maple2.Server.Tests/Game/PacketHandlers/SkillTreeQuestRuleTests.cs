using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A skill level's required quest (the tree check of Job 9, 11 and the tab save) is the client's
// CQuestManagerCommon::IsQuestRewarded (CSkillPointSimulator::CheckRequirements, skillpointsimulator.cpp:306): a held
// quest in state 2 (CQuest::IsRewarded). The server's Completed is the state it sends as 2; a started quest with every
// goal met (the client's IsQuestComplete, state 1) is not rewarded, for the client and the server alike.
public class SkillTreeQuestRuleTests {
    private const int QuestId = 500;

    private static (TestGameSession Test, GameSession Session) Start() {
        var test = new TestGameSession();
        GameSession session = SkillBookSaveTests.Setup(test);
        return (test, session);
    }

    [Test]
    public void ARewardedQuestPasses_AStartedOneWithItsGoalsMetDoesNot() {
        (TestGameSession test, GameSession session) = Start();
        Assert.That(session.Config.Skill.QuestRewarded(QuestId), Is.False, "not held");

        // No goals: every goal is met, the client's IsQuestComplete; still state 1, not rewarded.
        Quest started = test.SetQuest(QuestId, QuestState.Started);
        Assert.That(started.Conditions, Is.Empty);
        Assert.That(session.Config.Skill.QuestRewarded(QuestId), Is.False, "started, goals met");

        test.SetQuest(QuestId, QuestState.Completed);
        Assert.That(session.Config.Skill.QuestRewarded(QuestId), Is.True, "rewarded");
    }

    // The state the client's IsRewarded compares with 2 is the one the quest's block carries after its id.
    [TestCase(QuestState.Started, 1)]
    [TestCase(QuestState.Completed, 2)]
    public void TheStateIsSentAsTheClientReadsIt(QuestState state, int sent) {
        var writer = new ByteWriter();
        writer.WriteClass<Quest>(new Quest(TestGameSession.QuestData(QuestId)) { State = state });
        byte[] bytes = writer.ToArray();
        Assert.That(System.BitConverter.ToInt32(bytes, 4), Is.EqualTo(sent));
    }
}
