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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maple2.Server.Tests.Database;

// The metadata storages share the database options, not a lock: a slow read holds up only those that ask for the same
// row. A field's thread and every session's thread read here.
public class MetadataReadTests {
    private const int Slow = 90000001, Other = 90000002, Missing = 90000003;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    // Holds the read of the row Slow until the test lets it go.
    private sealed class SlowRow : IMaterializationInterceptor, IDisposable {
        public readonly ManualResetEventSlim Started = new(), Release = new();
        public volatile bool Fail;
        public int Reads;

        public object InitializedInstance(MaterializationInterceptionData data, object entity) {
            if (entity is StoredSkillMetadata { Id: Slow }) {
                Interlocked.Increment(ref Reads);
                Started.Set();
                Release.Wait(Limit * 3);
                if (Fail) {
                    throw new InvalidOperationException("The read failed.");
                }
            }
            return entity;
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
        string name = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot(); // one store for both options
        using (var rows = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name, root).Options)) {
            foreach (int id in new[] { Slow, Other }) {
                SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
                rows.SkillMetadata.Add(new StoredSkillMetadata(id, skill.Name, skill.Property, skill.State, new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data }));
            }
            rows.AchievementMetadata.Add(TestGameSession.Trophy(1, ConditionType.map, [1]));
            rows.SaveChanges();
        }
        context = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name, root).AddInterceptors(slow).Options);
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        skills = new SkillMetadataStorage(context);
    }

    [TearDown]
    public void TearDown() {
        slow.Dispose();
        context.Dispose();
    }

    private Task<SkillMetadata?> Ask(int id) => Task.Factory.StartNew(() => skills.TryGet(id, 1, out SkillMetadata? skill) ? skill : null, TaskCreationOptions.LongRunning);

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
}
