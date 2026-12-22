using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maple2.Server.Tests.Database;

// A list of items is read in one query. The skills of the lapenshards were looked up item by item, about 1,100 queries,
// at the first cast of a skill in no tree (a glide, an item skill), on the thread of the caster's field.
public class ItemListTests {
    private const int Shard = 41000000, Plain = 41000901, Missing = 41000902;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // The contexts that read an item: each read has its own.
    private sealed class ReadCount : IMaterializationInterceptor {
        public readonly ConcurrentDictionary<DbContextId, int> Reads = new();
        public int Rows;

        public object InitializedInstance(MaterializationInterceptionData data, object entity) {
            if (entity is ItemMetadata) {
                Reads.AddOrUpdate(data.Context.ContextId, 1, (_, rows) => rows + 1);
                System.Threading.Interlocked.Increment(ref Rows);
            }
            return entity;
        }
    }

    private ReadCount count = null!;
    private MetadataContext context = null!;
    private ItemMetadataStorage items = null!;

    [SetUp]
    public void SetUp() {
        count = new ReadCount();
        string name = Guid.NewGuid().ToString();
        var root = new InMemoryDatabaseRoot(); // one store for both options
        using (var rows = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name, root).Options)) {
            rows.ItemMetadata.AddRange(Enumerable.Range(1, 20)
                .Select(i => TestGameSession.Metadata(Shard + i) with { Skill = new ItemMetadataSkill(90000000 + i % 5, 1, 0, 0) }));
            rows.ItemMetadata.Add(TestGameSession.Metadata(Plain));
            rows.SaveChanges();
        }
        context = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(name, root).AddInterceptors(count).Options);
        context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.NoTracking;
        // The constructor runs SQL the in-memory provider lacks.
        items = (ItemMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(ItemMetadataStorage));
        typeof(MetadataStorage<int, ItemMetadata>).GetField("Context", Any)!.SetValue(items, context);
        typeof(MetadataStorage<int, ItemMetadata>).GetField("Cache", Any)!.SetValue(items, new LRUCache<int, ItemMetadata>(100, 5));
    }

    [TearDown]
    public void TearDown() {
        context.Dispose();
    }

    private static LapenshardUpgradeTable Upgrades(params int[] ids) => new(ids.ToDictionary(id => id,
        id => new LapenshardUpgradeTable.Entry(1, id, 0, 1, [], 0)));

    [Test]
    public void TheShardSkillsComeFromOneRead() {
        LapenshardUpgradeTable upgrades = Upgrades([.. Enumerable.Range(1, 20).Select(i => Shard + i), Plain, Missing]);

        HashSet<int> skills = SkillCastCheck.ShardSkills(upgrades, items);

        Assert.That(skills, Is.EquivalentTo(Enumerable.Range(90000000, 5)));
        Assert.That(count.Reads, Has.Count.EqualTo(1));
        Assert.That(SkillCastCheck.ShardSkills(upgrades, items), Is.SameAs(skills));
    }

    [Test]
    public void AListReadsOnlyWhatIsNotHeld() {
        Assert.That(items.TryGet(Shard + 1, out ItemMetadata? held), Is.True);

        items.Load([Shard + 1, Shard + 2, Shard + 2, Missing]);

        Assert.That(count.Rows, Is.EqualTo(2));
        Assert.That(items.TryGet(Shard + 1, out ItemMetadata? first) ? first : null, Is.SameAs(held));
        Assert.That(items.TryGet(Shard + 2, out ItemMetadata? second) ? second.Id : 0, Is.EqualTo(Shard + 2));
        Assert.That(items.TryGet(Missing, out _), Is.False);
        Assert.That(count.Rows, Is.EqualTo(2));
    }
}
