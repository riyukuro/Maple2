using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The login after a crash: what completed quests brought and the memory lost is made up (QuestManager.CatchUpProgress).
public partial class CompletionStoreTests {
    // A login's second run of the catch-up.
    private void CatchUpAgain() {
        typeof(QuestManager).GetField("caughtUp", Any)!.SetValue(session.Quest, false);
        session.Quest.CatchUpProgress();
    }

    // Exp past the next level: the level is taken in memory and not in the store, so what a crash leaves is the exp, and
    // the next login takes the level with it.
    [Test]
    public void AQuestsLevel_IsTakenAtTheNextLogin() {
        Login(Awakening());
        HoldQuest(exp: 1400);
        Progress? crash = null;
        test.World.OnRelease = () => crash ??= Stored();
        session.Quest.Complete(quest);
        Assert.That((InMemory().Level, InMemory().Exp), Is.EqualTo(((short) 2, 400L)));
        Assert.That((crash!.Value.Level, crash.Value.Exp), Is.EqualTo(((short) 1, 1400L)));

        // The login loads the row.
        session.Player.Value.Character.Level = crash.Value.Level;
        session.Player.Value.Character.Exp = crash.Value.Exp;
        test.TakeSent();
        session.Quest.CatchUpProgress();
        Assert.That((InMemory().Level, InMemory().Exp), Is.EqualTo(((short) 2, 400L)));
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.LevelUp));
        CatchUpAgain();
        Assert.That((InMemory().Level, InMemory().Exp), Is.EqualTo(((short) 2, 400L)));
    }

    // The awakening's catch-up at login. counted: its trophy was counted before.
    [TestCase(false, 200, Job.Knight, 1, TestName = "Awakening_LostByACrash_IsMade")]
    [TestCase(true, 200, Job.Newbie, 1, TestName = "Awakening_SetBackAfterwards_IsLeft")]
    [TestCase(false, 101, Job.Newbie, null, TestName = "Awakening_QuestCompletedOutsidePlay_IsLeft")]
    public void Awakening_AtLogin(bool counted, long end, Job job, int? trophy) {
        Login(Awakening());
        quest = Completed(Data(QuestId), end: end);
        if (counted) {
            session.ConditionUpdate(ConditionType.subjob_change, codeLong: (int) Job.Knight);
        }

        session.Quest.CatchUpProgress();
        CatchUpAgain();

        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(job));
        Assert.That(test.TrophyCounter(AwakeningTrophy), Is.EqualTo((long?) trophy));
    }

    // Awakened with its trophy lost: the trophy alone is counted.
    [Test]
    public void Awakening_Made_CountsItsTrophyOnce() {
        Login(Awakening());
        quest = Completed(Data(QuestId));
        session.Player.Value.Character.Job = Job.Knight;
        test.TakeSent();

        session.Quest.CatchUpProgress();
        CatchUpAgain();

        Assert.That(test.TrophyCounter(AwakeningTrophy), Is.EqualTo(1));
        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.Job));
    }

    // Without a trophy that would tell a crash from a set-back, and with the quest still open, nothing is changed.
    [Test]
    public void Awakening_NotTold_IsLeft() {
        Login();
        quest = Completed(Data(QuestId));
        session.Quest.CatchUpProgress();
        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Newbie));

        Login(Awakening());
        HoldQuest();
        session.Quest.CatchUpProgress();
        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Newbie));
    }

    // Trophies: raised to the completed quests they name, once, never above; one that counted already is left.
    [Test]
    public void Trophies_AreCountedAgainOnce() {
        const int counted = 22000903, wrongQuest = 22000904;
        Login(TestGameSession.Trophy(ClearTrophy, ConditionType.quest_clear, [1], [Other]),
            TestGameSession.Trophy(ManyTrophy, ConditionType.quest_clear, [2, 5], [Other, Counting, QuestId]),
            TestGameSession.Trophy(counted, ConditionType.quest, [9], [Other]),
            TestGameSession.Trophy(wrongQuest, ConditionType.quest_clear, [1], [1]));
        Completed(Data(Other));
        Completed(Data(Counting));
        // Counted three times already (more than the quests show): stays.
        session.ConditionUpdate(ConditionType.quest, counter: 3, codeLong: Other);

        session.Quest.CatchUpProgress();
        CatchUpAgain();

        Assert.Multiple(() => {
            Assert.That(test.TrophyCounter(ClearTrophy), Is.EqualTo(1));
            Assert.That(test.TrophyCounter(ManyTrophy), Is.EqualTo(2));
            Assert.That(test.TrophyCounter(counted), Is.EqualTo(3));
            Assert.That(test.TrophyCounter(wrongQuest), Is.Null);
        });

        // A completion made in play counts on top of it as ever.
        session.ConditionUpdate(ConditionType.quest_clear, codeLong: QuestId);
        Assert.That(test.TrophyCounter(ManyTrophy), Is.EqualTo(3));
    }

    // A repeatable quest, one completed outside play and an account quest (another character may have done it) say
    // nothing about this character's trophies; the account's own trophies count the account quest.
    [Test]
    public void Trophies_LeaveOutWhatDoesNotTell() {
        const int daily = 80000024, potion = 80000025, account = 80000026, accountTrophy = 22000905;
        Login(TestGameSession.Trophy(ManyTrophy, ConditionType.quest_clear, [9], [daily, potion, account]),
            TestGameSession.Trophy(accountTrophy, ConditionType.quest_clear, [9], [daily, potion, account]) with { AccountWide = true });
        Completed(Data(daily, repeat: 2));
        Completed(Data(potion), start: 100, end: 101);
        Completed(Data(account, account: 1));

        session.Quest.CatchUpProgress();

        Assert.That(test.TrophyCounter(ManyTrophy), Is.Null);
        Assert.That(test.TrophyCounter(accountTrophy), Is.EqualTo(1));
    }

    // Quests a level potion or a GM command ended before their stamp told it: five or more, each at most a second after
    // the one before. They count for no trophy, awaken nobody and count for no started quest; three that play completed
    // together (field missions that share a condition) count.
    [TestCase(5, 1, false)]
    [TestCase(3, 1, true)]
    [TestCase(5, 2, true)]
    public void QuestsCompletedInBulk_AreNotCounted(int quests, int apart, bool counts) {
        Login(Awakening(), TestGameSession.Trophy(ManyTrophy, ConditionType.quest_clear, [9], codeRange: (QuestId, QuestId + 10)));
        quest = Completed(Data(QuestId), end: 200);
        for (int i = 1; i < quests; i++) {
            Completed(Data(QuestId + 3 + i), end: 200 + i * apart);
        }

        session.Quest.CatchUpProgress();

        Assert.That(test.TrophyCounter(ManyTrophy), Is.EqualTo(counts ? quests : (long?) null));
        Assert.That(session.Player.Value.Character.Job, Is.EqualTo(counts ? Job.Knight : Job.Newbie));
    }

    // A condition on accepting a quest asks when that quest was started, not when it was completed.
    [TestCase(150, 0)]
    [TestCase(50, 1)]
    public void AStartedQuest_CountsTheQuestsAcceptedAfterItsStart(long started, int counter) {
        Login();
        Completed(Data(Other), start: 100, end: 200);
        QuestMetadata counting = Data(Counting, conditions: new ConditionMetadata(ConditionType.quest_accept, 1, new ConditionMetadata.Parameters(Integers: [Other]), null));
        test.Register(counting);
        Quest held = test.StartQuest(counting);
        held.StartTime = started;

        session.Quest.CatchUpProgress();

        Assert.That(held.Conditions[0].Counter, Is.EqualTo(counter));
    }

    // A started quest whose last count the catch-up fills is not completed by it: it stays with the player to hand in, and
    // the items it asks for stay in the bag.
    [Test]
    public void AStartedQuestFilledUp_IsNotCompleted_AndTakesNoItems() {
        const int item = 30000901;
        beforeStart = () => test.Store(TestGameSession.Metadata(item, slotMax: 99), 5);
        Login();
        Completed(Data(Other));
        QuestMetadata counting = Data(Counting, conditions: [
            new ConditionMetadata(ConditionType.quest_clear, 1, new ConditionMetadata.Parameters(Integers: [Other]), null),
            new ConditionMetadata(ConditionType.item_exist, 5, new ConditionMetadata.Parameters(Integers: [item]), null),
        ]);
        test.Register(counting);
        Quest held = test.StartQuest(counting);
        held.StartTime = 100;
        held.Conditions[1].Counter = 5;
        test.TakeSent();

        session.Quest.CatchUpProgress();

        Assert.Multiple(() => {
            Assert.That(session.Quest.CanComplete(held), Is.True, "filled");
            Assert.That((held.State, held.CompletionCount), Is.EqualTo((QuestState.Started, 0)));
            Assert.That(session.Item.Inventory.Find(item).Sum(stack => stack.Amount), Is.EqualTo(5));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.Quest).And.Not.Contain(SendOp.ItemInventory));
        });
    }

    // The catch-up runs while the player enters the field: a trophy row that cannot be made is left out, and the rest
    // of it and the entry go on.
    [Test]
    public void AStepThatFails_LeavesTheOthers() {
        Login(TestGameSession.Trophy(ClearTrophy, ConditionType.quest_clear, [1], [Other]));
        Completed(Data(Other));
        QuestMetadata counting = Data(Counting, conditions: new ConditionMetadata(ConditionType.quest_clear, 1, new ConditionMetadata.Parameters(Integers: [Other]), null));
        test.Register(counting);
        Quest held = test.StartQuest(counting);
        held.StartTime = 100;
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Achievement>().Any();

        Assert.DoesNotThrow(() => session.Quest.CatchUpProgress());
        test.FailSave = null;
        test.Errors.Clear();

        Assert.That(test.TrophyCounter(ClearTrophy), Is.Null);
        Assert.That(held.Conditions[0].Counter, Is.EqualTo(1));
    }

    // A started quest that asks for another quest: only one completed after its start counts.
    [TestCase(150, 1)]
    [TestCase(200, 0)]
    [TestCase(250, 0)]
    public void AStartedQuest_CountsTheQuestsCompletedAfterItsStart(long started, int counter) {
        Login();
        Completed(Data(Other), end: 200);
        QuestMetadata counting = Data(Counting, conditions: new ConditionMetadata(ConditionType.quest_clear, 1, new ConditionMetadata.Parameters(Integers: [Other]), null));
        test.Register(counting);
        Quest held = test.StartQuest(counting);
        held.StartTime = started;

        session.Quest.CatchUpProgress();
        CatchUpAgain();

        Assert.That(held.Conditions[0].Counter, Is.EqualTo(counter));
    }

    // Once: a quest completed later counted for itself.
    [Test]
    public void TheCatchUp_RunsOncePerLogin() {
        Login(TestGameSession.Trophy(ClearTrophy, ConditionType.quest_clear, [1], [Other]));
        session.Quest.CatchUpProgress();
        Completed(Data(Other));
        session.Quest.CatchUpProgress();
        Assert.That(test.TrophyCounter(ClearTrophy), Is.Null);
    }
}
