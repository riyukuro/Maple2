using System.Collections.Generic;
using System.Linq;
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

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Quest quest = null!;

    [TearDown]
    public void TearDown() => test.FailSave = null;

    private void Login(QuestState state, int meso = 0) {
        test = new TestGameSession();
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        QuestMetadata metadata = TestGameSession.QuestData(QuestId);
        metadata = metadata with {
            Basic = metadata.Basic with { Repeat = 1 },
            CompleteReward = metadata.CompleteReward with { Meso = meso },
        };
        test.Start();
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
}
