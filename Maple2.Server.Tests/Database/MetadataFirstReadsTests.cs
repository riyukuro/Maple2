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
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// The server reads a few rows of each table when it starts, so the first player does not pay for the first read.
public class MetadataFirstReadsTests {
    private const int Skill = 90000001, Item = 90000101;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private ConcurrentQueue<Type> read = null!;
    private MetadataContext context = null!;
    private SkillMetadataStorage skills = null!;
    private ItemMetadataStorage items = null!;

    [SetUp]
    public void SetUp() {
        read = new ConcurrentQueue<Type>();
    }

    // The storages over a database with these rows.
    private void Store(Action<MetadataContext> add) {
        context = MetadataRows.Database(add);
        MetadataRows.OnRead((_, row) => read.Enqueue(row.GetType()));
        skills = new SkillMetadataStorage(context);
        // The constructor runs SQL the in-memory provider lacks.
        items = (ItemMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(ItemMetadataStorage));
        typeof(MetadataStorage<int, ItemMetadata>).GetField("Context", Any)!.SetValue(items, context);
        typeof(MetadataStorage<int, ItemMetadata>).GetField("Cache", Any)!.SetValue(items, new LRUCache<int, ItemMetadata>(100, 5));
    }

    [TearDown]
    public void TearDown() {
        MetadataRows.OnRead(null);
        context.Dispose();
    }

    // The rows found in each table.
    private Dictionary<string, int> Run() {
        return new MetadataFirstReads(context, skills, new NpcMetadataStorage(context), items, new MapMetadataStorage(context), new MapEntityStorage(context),
            new MapDataStorage(context), new AiMetadataStorage(context), new TriggerScriptMetadata(context), new ScriptMetadataStorage(context),
            new RideMetadataStorage(context)).Steps().ToDictionary(step => step.Rows, step => step.Read());
    }

    [Test]
    public void AFewRowsOfATableAreReadThroughItsStorage() {
        Store(store => {
            for (int i = 0; i < 50; i++) {
                SkillMetadata skill = QuestConditionWiringTests.CastSkill(Skill + i);
                store.SkillMetadata.Add(new StoredSkillMetadata(skill.Id, skill.Name, skill.Property, skill.State, new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data }));
                store.ItemMetadata.Add(TestGameSession.Metadata(Item + i));
            }
        });

        Dictionary<string, int> found = Run();

        Assert.That(found["skills"], Is.EqualTo(8));
        Assert.That(read.Count(type => type == typeof(StoredSkillMetadata)), Is.EqualTo(8));
        Assert.That(read.Count(type => type == typeof(ItemMetadata)), Is.EqualTo(8));
        int before = read.Count;
        Assert.That(Enumerable.Range(Skill, 50).Count(id => skills.TryGet(id, 1, out _)), Is.EqualTo(50));
        Assert.That(read, Has.Count.EqualTo(before + 42), "the rows read first are held");
    }

    [Test]
    public void AnEmptyTableHasNoRowsAndIsNoError() {
        Store(_ => { });
        Assert.That(Run().Values, Is.All.Zero);
    }
}
