using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The metadata storages share the database options, not a lock: a slow read holds up only those that ask for the same
// row. A field's thread and every session's thread read here.
public class MetadataReadTests {
    private const int Slow = 90000001, Other = 90000002, Missing = 90000003;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // Holds the read of the row Slow until the test lets it go.
    private sealed class SlowRow : IDisposable {
        public readonly ManualResetEventSlim Started = new(), Release = new();
        public volatile bool Fail;
        public int Reads;

        public void OnRead(object entity) {
            if (entity is StoredSkillMetadata { Id: Slow }) {
                Interlocked.Increment(ref Reads);
                Started.Set();
                Release.Wait(Limit * 3);
                if (Fail) {
                    throw new InvalidOperationException("The read failed.");
                }
            }
        }

        public void Dispose() {
            Release.Set();
        }
    }

    private SlowRow slow = null!;
    private MetadataContext context = null!;
    private SkillMetadataStorage skills = null!;

    [SetUp]
    public void SetUp() {
        slow = new SlowRow();
        context = MetadataRows.Database(rows => {
            foreach (int id in new[] { Slow, Other }) {
                SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
                rows.SkillMetadata.Add(new StoredSkillMetadata(id, skill.Name, skill.Property, skill.State, 
                    id == Slow ? new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data, [2] = skill.Data } : new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data }));
            }
            rows.AchievementMetadata.Add(TestGameSession.Trophy(1, ConditionType.map, [1]));
        });
        MetadataRows.OnRead((_, row) => slow.OnRead(row));
        skills = new SkillMetadataStorage(context);
    }

    [TearDown]
    public void TearDown() {
        MetadataRows.OnRead(null);
        slow.Dispose();
        context.Dispose();
    }

    private Task<SkillMetadata?> Ask(int id, short level = 1) => Task.Factory.StartNew(() => skills.TryGet(id, level, out SkillMetadata? skill) ? skill : null, TaskCreationOptions.LongRunning);

    [Test]
    public void ASlowSkillDoesNotHoldUpAnotherSkill() {
        Task<SkillMetadata?> first = Ask(Slow);
        Assert.That(slow.Started.Wait(Limit), Is.True);

        Task<SkillMetadata?> other = Ask(Other);
        Assert.That(other.Wait(Limit), Is.True, "waited for the other skill's read");
        Assert.That(other.Result!.Id, Is.EqualTo(Other));
        Assert.That(first.IsCompleted, Is.False);

        slow.Release.Set();
        Assert.That(first.Wait(Limit), Is.True);
        Assert.That(first.Result!.Id, Is.EqualTo(Slow));
    }

    [Test]
    public void ASlowSkillDoesNotHoldUpAnotherStorage() {
        var achievements = new AchievementMetadataStorage(context);
        Task<SkillMetadata?> first = Ask(Slow);
        Assert.That(slow.Started.Wait(Limit), Is.True);

        Task<bool> other = Task.Factory.StartNew(() => achievements.TryGet(1, out _), TaskCreationOptions.LongRunning);
        Assert.That(other.Wait(Limit), Is.True, "waited for the skill's read");
        Assert.That(other.Result, Is.True);
        Assert.That(first.IsCompleted, Is.False);
    }

    [Test]
    public void ManyAskersOfOneSkillShareOneRead() {
        Task<SkillMetadata?>[] askers = Enumerable.Range(0, 8).Select(_ => Ask(Slow)).ToArray();
        Assert.That(slow.Started.Wait(Limit), Is.True);
        slow.Release.Set();

        Assert.That(Task.WaitAll(askers, Limit), Is.True);
        Assert.That(askers.Select(asker => asker.Result), Is.All.SameAs(askers[0].Result));
        Assert.That(slow.Reads, Is.EqualTo(1));
        Assert.That(skills.TryGet(Slow, 1, out SkillMetadata? later), Is.True);
        Assert.That(later, Is.SameAs(askers[0].Result));
    }

    // One row holds all levels. Each level had a read of its own, and the later one replaced the objects of the first.
    [Test]
    public void AskersOfTwoLevelsShareOneRead() {
        Task<SkillMetadata?> first = Ask(Slow);
        Assert.That(slow.Started.Wait(Limit), Is.True);
        Task<SkillMetadata?> second = Ask(Slow, 2);
        Assert.That(second.Wait(TimeSpan.FromMilliseconds(300)), Is.False);
        slow.Release.Set();

        Assert.That(Task.WaitAll([first, second], Limit), Is.True);
        Assert.That(slow.Reads, Is.EqualTo(1));
        Assert.That((first.Result!.Level, second.Result!.Level), Is.EqualTo(((short) 1, (short) 2)));
        Assert.That(skills.TryGet(Slow, 1, out SkillMetadata? held) && ReferenceEquals(held, first.Result), Is.True);
    }

    [Test]
    public void TheTrophyListKeepsAHeldTrophy() {
        var achievements = new AchievementMetadataStorage(context);
        Assert.That(achievements.TryGet(1, out AchievementMetadata? held), Is.True);

        Assert.That(achievements.GetType(ConditionType.map).Single(), Is.SameAs(held));
        Assert.That(achievements.TryGet(1, out AchievementMetadata? later) ? later : null, Is.SameAs(held));
    }

    // The debug command that gives all trophies read the whole table again, on the thread of the map.
    [Test]
    public void AllTrophiesComeFromTheHeldList() {
        var achievements = new AchievementMetadataStorage(context);
        achievements.Load();
        int rows = 0;
        MetadataRows.OnRead((_, _) => Interlocked.Increment(ref rows));

        Assert.That(achievements.GetAll().Select(trophy => trophy.Id), Is.EqualTo(new[] { 1 }));
        Assert.That(rows, Is.Zero);
    }

    [Test]
    public void AFailedReadIsDoneAgain() {
        slow.Release.Set();
        slow.Fail = true;
        Assert.That(() => skills.TryGet(Slow, 1, out _), Throws.InvalidOperationException);

        slow.Fail = false;
        Assert.That(skills.TryGet(Slow, 1, out SkillMetadata? skill), Is.True);
        Assert.That(skill!.Id, Is.EqualTo(Slow));
    }

    [Test]
    public void AMissingSkillIsNotFound() {
        Assert.That(skills.TryGet(Missing, 1, out _), Is.False);
        Assert.That(skills.TryGet(Other, 2, out _), Is.False);
        Assert.That(skills.TryGet(Other, 1, out _), Is.True);
    }

    // Skills and effects of the data name levels it lacks, so a hit asks for the same one again and again: each time was
    // a read of the row, and each hit logged the missing effect.
    [Test]
    public void AMissingLevelIsReadOnce() {
        int reads = 0;
        MetadataRows.OnRead((_, row) => { if (row is StoredSkillMetadata) { Interlocked.Increment(ref reads); } });
        for (int i = 0; i < 3; i++) {
            Assert.That(skills.TryGet(Other, 2, out _), Is.False);
        }
        Assert.That(reads, Is.EqualTo(1));
        skills.InvalidateCache();
        Assert.That(skills.TryGet(Other, 2, out _), Is.False);
        Assert.That(reads, Is.EqualTo(2));
    }

    [Test]
    public void AMissingEffectIsNotedOnce() {
        Assert.That(skills.TryGetEffect(Missing, 1, out _), Is.False);
        Assert.That(skills.NoteMissingEffect(Missing, 1), Is.True);
        Assert.That(skills.TryGetEffect(Missing, 1, out _), Is.False);
        Assert.That(skills.NoteMissingEffect(Missing, 1), Is.False);
        Assert.That(skills.TryGetEffect(Missing, 2, out _), Is.False);
        Assert.That(skills.NoteMissingEffect(Missing, 2), Is.True);
    }
}
