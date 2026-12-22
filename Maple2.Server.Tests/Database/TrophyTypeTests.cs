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

// The trophies of a condition type are asked for by nearly every action of a player (a jump, a fall, a kill, a map
// entry): the table is read once for all types, not once for each type at its first action.
public class TrophyTypeTests {
    private sealed class RowCount : IMaterializationInterceptor {
        public int Rows;

        public object InitializedInstance(MaterializationInterceptionData data, object entity) {
            if (entity is AchievementMetadata) {
                Interlocked.Increment(ref Rows);
            }
            return entity;
        }
    }

    private RowCount count = null!;
    private MetadataContext context = null!;
    private AchievementMetadataStorage trophies = null!;

    [SetUp]
    public void SetUp() {
        count = new RowCount();
        string name = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot(); // one store for both options
        using (var rows = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name, root).Options)) {
            AchievementMetadata both = TestGameSession.Trophy(2, ConditionType.map, [1, 2]);
            rows.AchievementMetadata.AddRange(
                TestGameSession.Trophy(4, ConditionType.map, [1, 5, 9]),
                TestGameSession.Trophy(3, ConditionType.npc, [1]),
                both with {
                    Grades = new Dictionary<int, AchievementMetadataGrade> {
                        [1] = both.Grades[1],
                        [2] = both.Grades[2] with { Condition = both.Grades[2].Condition with { Type = ConditionType.npc } },
                    },
                });
            rows.SaveChanges();
        }
        context = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name, root).AddInterceptors(count).Options);
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        trophies = new AchievementMetadataStorage(context);
    }

    [TearDown]
    public void TearDown() {
        context.Dispose();
    }

    private int[] Ids(ConditionType type) => trophies.GetType(type).Select(trophy => trophy.Id).ToArray();

    [Test]
    public void EveryTypeComesFromOneRead() {
        foreach (ConditionType type in Enum.GetValues<ConditionType>().Distinct()) {
            trophies.GetType(type);
        }
        Assert.That(count.Rows, Is.EqualTo(3));
    }

    [Test]
    public void AskersOfDifferentTypesShareTheRead() {
        ConditionType[] types = [ConditionType.map, ConditionType.npc, ConditionType.jump, ConditionType.map];
        using var start = new Barrier(types.Length);
        Task[] askers = types.Select(type => Task.Factory.StartNew(() => {
            start.SignalAndWait();
            trophies.GetType(type);
        }, TaskCreationOptions.LongRunning)).ToArray();
        Assert.That(Task.WaitAll(askers, TimeSpan.FromSeconds(10)), Is.True);
        Assert.That(count.Rows, Is.EqualTo(3));
    }

    [Test]
    public void ATrophyIsListedOnceUnderEachOfItsTypes() {
        Assert.Multiple(() => {
            Assert.That(Ids(ConditionType.map), Is.EqualTo(new[] { 2, 4 }));
            Assert.That(Ids(ConditionType.npc), Is.EqualTo(new[] { 2, 3 }));
            Assert.That(Ids(ConditionType.jump), Is.Empty);
        });
    }

    [Test]
    public void ClearedTrophiesAreReadAgain() {
        trophies.GetType(ConditionType.map);
        trophies.InvalidateCache();
        Assert.That(Ids(ConditionType.map), Is.EqualTo(new[] { 2, 4 }));
        Assert.That(count.Rows, Is.EqualTo(6));
    }
}
