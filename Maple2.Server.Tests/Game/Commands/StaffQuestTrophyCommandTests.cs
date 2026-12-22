using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Commands;

// GM "quest <id> --state Completed" and "player trophy <id> --grade <n>" do what they are asked for.
public class StaffQuestTrophyCommandTests {
    // Before, a quest the character did not hold was only started.
    [Test]
    public void QuestCompleted_AQuestNotHeld_IsCompleted() {
        const int questId = 10000001;
        var test = new TestGameSession();
        // The tables a start and a completion read.
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        GameSession session = test.Start();
        test.Register(TestGameSession.QuestData(questId));
        test.EnterMap(TestGameSession.Map(2000023));

        var console = new TestConsole();
        int exitCode = new QuestCommand(session, session.QuestMetadata).Invoke([$"{questId}", "--state", "Completed"], console);
        Assert.That(exitCode, Is.EqualTo(0), console.Error.ToString());

        Assert.That(session.Quest.TryGetQuest(questId, out Quest? quest), Is.True);
        Assert.That(quest!.State, Is.EqualTo(QuestState.Completed));
    }

    // Before, every grade up to the last was given.
    [TestCase("1", 1L)]
    [TestCase("2", 10L)]
    [TestCase("0", 100L)]
    public void Trophy_GivesTheGradeAskedFor(string grade, long counter) {
        const int trophyId = 21000001;
        var test = new TestGameSession();
        test.AddAchievement(TestGameSession.Trophy(trophyId, ConditionType.map, [1, 10, 100]));
        GameSession session = test.Start();

        new PlayerCommand(session, session.AchievementMetadata).Invoke(["trophy", $"{trophyId}", "--grade", grade], new TestConsole());

        Assert.That(test.TrophyCounter(trophyId), Is.EqualTo(counter));
    }
}
