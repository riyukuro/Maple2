using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The quest list is read once, whoever asks first, and its read holds up nobody who asks for something else.
public class MetadataListTests {
    private const int First = 90000001, Quests = 20, Skill = 90000101;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // Holds the read of the first quest until the test lets it go.
    private sealed class SlowQuests : IDisposable {
        public readonly ManualResetEventSlim Started = new(), Release = new();
        public int Rows;

        public void OnRead(object entity) {
            if (entity is QuestMetadata) {
                Interlocked.Increment(ref Rows);
                Started.Set();
                Release.Wait(Limit * 3);
            }
        }

        public void Dispose() {
            Release.Set();
        }
    }

    private SlowQuests slow = null!;
    private MetadataContext context = null!;
    private QuestMetadataStorage quests = null!;

    [SetUp]
    public void SetUp() {
        slow = new SlowQuests();
        context = MetadataRows.Database(rows => {
            rows.QuestMetadata.AddRange(Enumerable.Range(First, Quests).Select(id => TestGameSession.QuestData(id)));
            SkillMetadata skill = QuestConditionWiringTests.CastSkill(Skill);
            rows.SkillMetadata.Add(new StoredSkillMetadata(Skill, skill.Name, skill.Property, skill.State, new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data }));
        });
        MetadataRows.OnRead((_, row) => slow.OnRead(row));
        quests = new QuestMetadataStorage(context);
    }

    [TearDown]
    public void TearDown() {
        MetadataRows.OnRead(null);
        slow.Dispose();
        context.Dispose();
    }

    private Task<int> Ask() => Task.Factory.StartNew(() => quests.GetQuests().Count(), TaskCreationOptions.LongRunning);

    [Test]
    public void ManyAskersOfTheQuestListShareOneRead() {
        Task<int>[] askers = Enumerable.Range(0, 8).Select(_ => Ask()).ToArray();
        Assert.That(slow.Started.Wait(Limit), Is.True);
        slow.Release.Set();

        Assert.That(Task.WaitAll(askers, Limit), Is.True);
        Assert.That(askers.Select(asker => asker.Result), Is.All.EqualTo(Quests));
        Assert.That(slow.Rows, Is.EqualTo(Quests));
    }

    [Test]
    public void TheQuestListKeepsAHeldQuest() {
        slow.Release.Set();
        Assert.That(quests.TryGet(First, out QuestMetadata? held), Is.True);

        Assert.That(quests.GetQuests().Single(quest => quest.Id == First), Is.SameAs(held));
        Assert.That(quests.TryGet(First, out QuestMetadata? later) ? later : null, Is.SameAs(held));
    }

    // The list was empty for good once the cache was cleared.
    [Test]
    public void AClearedQuestListIsReadAgain() {
        slow.Release.Set();
        Assert.That(quests.GetQuests().Count(), Is.EqualTo(Quests));

        quests.InvalidateCache();

        Assert.That(quests.GetQuests().Count(), Is.EqualTo(Quests));
    }

    [Test]
    public void TheQuestListDoesNotHoldUpASkill() {
        var skills = new SkillMetadataStorage(context);
        Task<int> list = Ask();
        Assert.That(slow.Started.Wait(Limit), Is.True);

        Task<bool> skill = Task.Factory.StartNew(() => skills.TryGet(Skill, 1, out _), TaskCreationOptions.LongRunning);
        Assert.That(skill.Wait(Limit), Is.True, "waited for the quest list");
        Assert.That(skill.Result, Is.True);
        Assert.That(list.IsCompleted, Is.False);
    }
}
