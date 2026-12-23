using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// A level potion completes the epic quests below its level. When one of them is a quest that opens the alliance
// missions (the pick methods' reloadOnComplete; KR 91000015 and 50101050), the fame board's lists (Quest 0x1F/0x20,
// questmanager_2.cpp:1145) are made again, as a completion by the quest's NPC does.
public class QuestLevelPotionTests {
    private const int Opener = 50101050;
    private const int Other = 50101040;

    private TestGameSession test = null!;
    private GameSession session = null!;

    private void Login(int reloadOnComplete) {
        test = new TestGameSession();
        var method = new FameTable.PickMethod(false, 2, [0, 1], 0, reloadOnComplete,
            [new FameTable.Alliance(AllianceType.KritiasMapleAlliance, 0)]);
        test.SetTable(new FameTable([method], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.Start();
        session = test.Session;
        session.QuestMetadata.GetQuests(); // loaded first: the first load returns only the stored quests
        test.Register(TestGameSession.QuestData(Opener));
        test.Register(TestGameSession.QuestData(Other));
        // Held as started: the test storage gives no row back for a quest the potion would create.
        test.StartQuest(TestGameSession.QuestData(Opener));
        test.TakeSent();
    }

    private int DailyLists() {
        byte[] head = QuestPacket.DailyAllianceMissions(false, []).ToArray()[..4];
        return test.TakeSent().Count(sent => TestGameSession.Op(sent) == SendOp.Quest && sent.AsSpan(0, 4).SequenceEqual(head));
    }

    [Test]
    public void CompletingTheOpenerMakesTheListsAgain() {
        Login(Opener);
        session.Quest.LevelPotion(69);
        Assert.That(session.Quest.TryGetQuest(Opener, out var quest) ? quest.State : QuestState.None, Is.EqualTo(QuestState.Completed));
        Assert.That(DailyLists(), Is.EqualTo(1));
        Assert.That(test.Errors, Is.Empty);
    }

    // The potion's last quest stops the run whether it was held in progress or done before: a held one was completed
    // without the stop, and a done one was passed over, so the quests after it were completed too.
    [TestCase(QuestState.Started)]
    [TestCase(QuestState.Completed)]
    public void TheLastQuestStopsTheRunWhenHeld(QuestState held) {
        Login(91000015);
        test.StartQuest(TestGameSession.QuestData(Other)).State = held;
        session.Quest.LevelPotion(69, Other);
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(Other, out var other) ? other.State : QuestState.None, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Quest.TryGetQuest(Opener, out var after) ? after.State : QuestState.None, Is.EqualTo(QuestState.Started));
        });
    }

    // A held quest the potion completes advances the job, grants its chapter's skill/stat points, and persists as
    // Completed in the database directly inside LevelPotion (matching newly created quests).
    [Test]
    public void AHeldQuest_AdvancesJobGrantsChapterPointsAndPersists() {
        Login(91000015);
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        typeof(ConfigManager).GetField("skillPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Config, new SkillPoint());
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata> {
            [Job.Newbie] = new(Job.Newbie, Job.Knight, 0, Opener),
        }));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry> {
            [1] = new(1, Opener, Opener, [new ChapterBookTable.Entry.SkillPoint(2, 0)], 3, []),
        }));
        session.Quest.LevelPotion(69);
        using GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Knight));
            Assert.That(session.Config.ExtraSkillPoints()[0], Is.EqualTo(2));
            Assert.That(session.Config.StatPoints(AttributePointSource.Quest), Is.EqualTo(3));
            Assert.That(db.GetQuests(test.CharacterId)[Opener].State, Is.EqualTo(QuestState.Completed));
        });
    }

    // A potion stopped before its save: the job's end quest is a completed row, the job is the old one and the potion is
    // back. The next potion makes the job change. counted: the awakening was counted, the job was set back since.
    [TestCase(false, Job.Knight)]
    [TestCase(true, Job.Newbie)]
    public void AJobQuestCompletedWithoutItsJob_IsMadeUp(bool counted, Job job) {
        Login(91000015);
        PacketHandlers.ProgressionOrderTests.LoadConfig(test, session);
        typeof(ConfigManager).GetField("skillPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Config, new SkillPoint());
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata> {
            [Job.Newbie] = new(Job.Newbie, Job.Knight, 0, Opener),
        }));
        test.AddAchievement(TestGameSession.Trophy(90100000, ConditionType.subjob_change, [1], [(int) Job.Knight]));
        if (counted) {
            session.ConditionUpdate(ConditionType.subjob_change, codeLong: (int) Job.Knight);
        }
        Assert.That(session.Quest.TryGetQuest(Opener, out var opener), Is.True);
        opener!.State = QuestState.Completed;

        session.Quest.LevelPotion(69);

        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(job));
        Assert.That(test.TrophyCounter(90100000), Is.EqualTo(1));
    }

    [Test]
    public void OtherQuestsDoNot() {
        Login(91000015);
        session.Quest.LevelPotion(69);
        Assert.That(DailyLists(), Is.EqualTo(0));
    }
}
