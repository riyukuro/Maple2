using System;
using System.Collections.Concurrent;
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

// Each metadata read has a context, and so a connection, of its own. A full map that asks for many rows at once must
// not take every connection of the pool: the readers that find none fail after 15 seconds.
public class MetadataConnectionTests {
    private const int First = 90000001, Count = 60, Most = 16;

    [TearDown]
    public void TearDown() {
        MetadataRows.OnRead(null);
    }

    [Test]
    public void ManyRowsAtOnceTakeFewConnections() {
        using MetadataContext context = MetadataRows.Database(rows => {
            foreach (int id in Enumerable.Range(First, Count)) {
                SkillMetadata skill = QuestConditionWiringTests.CastSkill(id);
                rows.SkillMetadata.Add(new StoredSkillMetadata(id, skill.Name, skill.Property, skill.State, new Dictionary<short, SkillMetadataLevel> { [1] = skill.Data }));
            }
        });
        int open = 0, most = 0;
        MetadataRows.OnRead((_, _) => {
            int now = Interlocked.Increment(ref open);
            int seen;
            while (now > (seen = Volatile.Read(ref most)) && Interlocked.CompareExchange(ref most, now, seen) != seen) { }
            Thread.Sleep(50);
            Interlocked.Decrement(ref open);
        });
        var skills = new SkillMetadataStorage(context);

        Task<bool>[] askers = Enumerable.Range(First, Count)
            .Select(id => Task.Factory.StartNew(() => skills.TryGet(id, 1, out _), TaskCreationOptions.LongRunning)).ToArray();

        Assert.That(Task.WaitAll(askers, TimeSpan.FromSeconds(60)), Is.True);
        Assert.That(askers.Select(asker => asker.Result), Is.All.True);
        Assert.That(most, Is.InRange(2, Most));
    }

    // The storages share one context object. One that read with it while another one was made failed both.
    [Test]
    public void AStorageIsMadeWithoutTheSharedContext() {
        using MetadataContext context = MetadataRows.Database(rows => rows.ExportedUgcMapMetadata.Add(new ExportedUgcMapMetadata("home", default, [], [])));
        var readers = new ConcurrentBag<DbContext>();
        MetadataRows.OnRead((reader, _) => readers.Add(reader));

        var maps = new MapMetadataStorage(context);

        Assert.That(maps.TryGetExportedUgc("home", out _), Is.True);
        Assert.That(readers, Is.Not.Empty);
        Assert.That(readers, Has.None.SameAs(context));
    }
}
