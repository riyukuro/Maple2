using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Error;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The quest in memory around its store (QuestManager.Start, Complete): a session save of another thread waits for the
// account lock the store holds, and writes what the memory holds when it gets it. Made-up quest ids.
public class QuestStoreTests {
    private const int QuestId = 80000011;
    private const int OtherQuestId = 80000012;
    private const int ScrollId = 20000911;
    private const int GiftId = 20000912;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Quest quest = null!;

    [TearDown]
    public void TearDown() {
        test.FailSave = null;
        TestGameSession.KeepAtCommit();
    }

    private void Login(QuestState state, int meso = 0, int exp = 0, bool giving = false) {
        test = new TestGameSession();
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.Start();
        QuestMetadata metadata = giving ? Giving(QuestId) : TestGameSession.QuestData(QuestId);
        metadata = metadata with {
            Basic = metadata.Basic with { Repeat = 1 },
            CompleteReward = metadata.CompleteReward with { Meso = meso, Exp = exp },
        };
        test.Register(metadata);
        quest = test.StartQuest(metadata);
        quest.State = state;
        quest.StartTime = 100;
        if (state == QuestState.Completed) {
            quest.EndTime = 200;
            quest.CompletionCount = 1;
        }
        test.TakeSent();
    }

    private void FailQuestRow() => test.FailSave = context =>
        context.ChangeTracker.Entries<Maple2.Database.Model.Quest>().Any(entry => entry.State == EntityState.Modified);

    // Before, the quest was opened again only after the lock was let go: a save in between stored it completed with
    // nothing paid.
    [Test]
    public void Complete_NotStored_IsOpenBeforeTheLockIsLetGo() {
        Login(QuestState.Started, meso: 500);
        (QuestState, int, long)? atRelease = null;
        test.World.OnRelease = () => atRelease ??= (quest.State, quest.CompletionCount, session.Currency.Meso);
        FailQuestRow();

        Assert.That(session.Quest.Complete(quest), Is.False);

        Assert.That(atRelease, Is.EqualTo((QuestState.Started, 0, 0L)));
    }

    // Before, a refused start put the completed quest back only after the lock was let go: a save in between stored it
    // started, without its accept items.
    [Test]
    public void StartAgain_NotStored_IsCompletedBeforeTheLockIsLetGo() {
        Login(QuestState.Completed);
        (QuestState, long, long)? atRelease = null;
        test.World.OnRelease = () => atRelease ??= (quest.State, quest.StartTime, quest.EndTime);
        FailQuestRow();

        Assert.That(session.Quest.Start(QuestId, bypassRequirements: true), Is.EqualTo(QuestError.s_quest_error_accept_fail));

        Assert.That(atRelease, Is.EqualTo((QuestState.Completed, 100L, 200L)));
    }

    // A quest another thread completed while this completion waited for the lock is paid once.
    [Test]
    public void Complete_CompletedWhileWaitingForTheLock_PaysNothing() {
        Login(QuestState.Started, meso: 500);
        test.World.OnAcquire = () => quest.State = QuestState.Completed;

        Assert.That(session.Quest.Complete(quest), Is.False);

        test.World.OnAcquire = null;
        Assert.That((session.Currency.Meso, quest.State, quest.CompletionCount), Is.EqualTo((0L, QuestState.Completed, 0)));
    }

    private Item Scroll() {
        Item scroll = test.Store(TestGameSession.Metadata(ScrollId));
        Assert.That(session.Item.Inventory.Add(scroll), Is.True);
        return scroll;
    }

    private (QuestState State, long StartTime, long EndTime, int Completions)? StoredQuest(int questId) {
        using var context = new Ms2Context(test.Options);
        return context.Quest.AsNoTracking().Where(row => row.OwnerId == test.CharacterId && row.Id == questId).AsEnumerable()
            .Select(row => ((QuestState, long, long, int)?) (row.State, row.StartTime, row.EndTime, row.CompletionCount))
            .SingleOrDefault();
    }

    private (int CompletionCount, long GrantTime)? StoredGrant(int questId) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetQuestAcceptReward(test.CharacterId, questId);
    }

    // A quest that gives an item at its start.
    private QuestMetadata Giving(int questId) {
        test.EnterMap(TestGameSession.Map(2000062));
        test.Register(TestGameSession.Metadata(GiftId));
        QuestMetadata data = TestGameSession.QuestData(questId);
        data = data with {
            Basic = data.Basic with { Repeat = 1 },
            AcceptReward = data.AcceptReward with { EssentialItem = [new QuestMetadataReward.Item(GiftId, 1, 1)] },
        };
        test.Register(data);
        return data;
    }

    // The item the completion uses up leaves the bag between its save and the commit: nothing is paid, and the rows say
    // so at once. Before, the stored quest stayed completed, and the stored exp paid, until the next session save.
    [Test]
    public void Complete_AnItemGoneAtTheCommit_IsWrittenBack() {
        Login(QuestState.Started, meso: 500, exp: 70);
        Item scroll = Scroll();
        long exp = test.StoredCharacter().Exp;
        test.LoseAtCommit(scroll.Uid);

        Assert.That(session.Quest.Complete(quest, bypassConditions: true, consume: [(scroll.Uid, 1)]), Is.False);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(scroll.Uid), Is.Null, "the item left at the commit");
            Assert.That((quest.State, quest.CompletionCount, session.Currency.Meso), Is.EqualTo((QuestState.Started, 0, 0L)));
            Assert.That(StoredQuest(QuestId)?.State, Is.EqualTo(QuestState.Started));
            Assert.That(StoredQuest(QuestId)?.Completions, Is.Zero);
            Assert.That(test.StoredMeso(), Is.Zero);
            Assert.That(test.StoredCharacter().Exp, Is.EqualTo(exp));
        });
    }

    // The scroll of a new quest leaves the bag between its save and the commit: no quest is held, and no row of it or of
    // its accept items' grant stays. Before, both stayed: the next login held the quest, its accept items never given.
    [Test]
    public void Start_AScrollGoneAtTheCommit_LeavesNoRow() {
        Login(QuestState.Started);
        Giving(OtherQuestId);
        Item scroll = Scroll();
        test.LoseAtCommit(scroll.Uid);

        Assert.That(session.Quest.Start(OtherQuestId, bypassRequirements: true, take: [(scroll.Uid, 1)]), Is.EqualTo(QuestError.s_quest_error_accept_fail));

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(scroll.Uid), Is.Null, "the scroll left at the commit");
            Assert.That(session.Quest.TryGetQuest(OtherQuestId, out _), Is.False);
            Assert.That(StoredQuest(OtherQuestId), Is.Null);
            Assert.That(StoredGrant(OtherQuestId), Is.Null);
            Assert.That(session.Item.Inventory.Find(GiftId), Is.Empty);
        });

        // The next start gives the quest and its item.
        Item second = Scroll();
        Assert.That(session.Quest.Start(OtherQuestId, bypassRequirements: true, take: [(second.Uid, 1)]), Is.EqualTo(QuestError.none));
        Assert.That(StoredQuest(OtherQuestId)?.State, Is.EqualTo(QuestState.Started));
        Assert.That(session.Item.Inventory.Find(GiftId).Sum(item => item.Amount), Is.EqualTo(1));
    }

    // The same for a completed quest started again: its row stays completed, and the grant is the one before the start
    // (none, or the first run's).
    [TestCase(false)]
    [TestCase(true)]
    public void StartAgain_AScrollGoneAtTheCommit_IsWrittenBack(bool granted) {
        Login(QuestState.Completed, giving: true);
        using (GameStorage.Request db = test.Storage.Context()) {
            db.SaveQuests(test.CharacterId, [quest]);
            if (granted) {
                db.StageQuestAcceptReward(test.CharacterId, QuestId, 0, 100);
                db.SaveChanges();
            }
        }
        var before = StoredQuest(QuestId);
        Item scroll = Scroll();
        test.LoseAtCommit(scroll.Uid);

        Assert.That(session.Quest.Start(QuestId, bypassRequirements: true, take: [(scroll.Uid, 1)]), Is.EqualTo(QuestError.s_quest_error_accept_fail));

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(scroll.Uid), Is.Null, "the scroll left at the commit");
            Assert.That((quest.State, quest.StartTime, quest.EndTime), Is.EqualTo((QuestState.Completed, 100L, 200L)));
            Assert.That(before?.State, Is.EqualTo(QuestState.Completed));
            Assert.That(StoredQuest(QuestId), Is.EqualTo(before));
            Assert.That(StoredGrant(QuestId), Is.EqualTo(granted ? (0, 100L) : ((int, long)?) null));
        });
    }
}
