using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// The start-up check that the metadata database has every column the model reads. The statements are checked on
// the model alone; the run against a database is skipped unless MS2_TEST_DATA_DB holds the connection string of a
// scratch MySQL metadata database written by the current Maple2.File.Ingest.
public class MetadataSchemaCheckTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_DATA_DB");

    // The scratch database the way the ingest makes it (EnsureCreated on the model): an empty one gets its tables, and
    // its item table one item with a client rank, as an ingest with the played client writes; an ingested one is left.
    private static MetadataContext Scratch() {
        var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options);
        context.Database.EnsureCreated();
        if (MetadataSchemaCheck.ItemClientRanks(context).Items == 0) {
            ItemMetadata item = TestGameSession.Metadata(20000005);
            context.ItemMetadata.Add(item with { Property = item.Property with { ClientRank = 1 } });
            context.SaveChanges();
        }
        return context;
    }

    private static MetadataContext InMemory() =>
        new(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Test]
    public void Probes_NameEveryColumnOfTheTrophyTable() {
        using MetadataContext context = InMemory();
        Dictionary<string, string> probes = MetadataSchemaCheck.Probes(context.Model).ToDictionary(probe => probe.Table, probe => probe.Sql);

        Assert.That(probes, Contains.Key("achievement"));
        string sql = probes["achievement"];
        Assert.That(sql, Does.StartWith("SELECT `"));
        Assert.That(sql, Does.EndWith(" FROM `achievement` LIMIT 0"));
        foreach (string column in new[] { "Id", "Name", "AccountWide", "Category", "CategoryTags", "Grades", "Locked" }) {
            Assert.That(sql, Does.Contain($"`{column}`"));
        }
    }

    [Test]
    public void Probes_CoverEveryTableOnce() {
        using MetadataContext context = InMemory();
        List<string> tables = MetadataSchemaCheck.Probes(context.Model).Select(probe => probe.Table).ToList();

        Assert.That(tables, Is.Unique);
        Assert.That(tables, Is.SupersetOf(new[] { "achievement", "additional-effect", "ugcmap" }));
        Assert.That(tables, Has.Count.EqualTo(context.Model.GetEntityTypes().Count()));
    }

    [Test]
    public void StaleTables_NoneInACurrentDatabase() {
        if (Connection == null) {
            Assert.Ignore("MS2_TEST_DATA_DB is not set");
        }
        using MetadataContext context = Scratch();

        Assert.That(MetadataSchemaCheck.StaleTables(context), Is.Empty);
    }

    [Test]
    public void ClientRankWarning_OnlyForItemsWithoutAnyRank() {
        if (ClientVersion.IsGms2) {
            Assert.That(MetadataSchemaCheck.ClientRankWarning(35463, 0), Is.Null);
        } else {
            Assert.That(MetadataSchemaCheck.ClientRankWarning(35463, 0), Does.Contain("MS2_PLAYED_CLIENT_XML").And.Contain("35463"));
        }
        Assert.That(MetadataSchemaCheck.ClientRankWarning(35463, 30048), Is.Null);
        Assert.That(MetadataSchemaCheck.ClientRankWarning(0, 0), Is.Null);
    }

    [Test]
    public void LookWarning_OnlyWithoutTheClientsLimits() {
        Assert.That(MetadataSchemaCheck.LookWarning(35463, 0, false), Does.Contain("35463").And.Contain("not checked"));
        Assert.That(MetadataSchemaCheck.LookWarning(35463, 0, true), Does.Contain("35463").And.Contain("not checked"));
        Assert.That(MetadataSchemaCheck.LookWarning(35463, 30048, false), Does.Contain("color palettes"));
        Assert.That(MetadataSchemaCheck.LookWarning(35463, 30048, true), Is.Null);
        Assert.That(MetadataSchemaCheck.LookWarning(0, 0, false), Is.Null);
    }

    // A database written with the played client: the KR client ranks 30048 of its items.
    [Test]
    public void ItemClientRanks_CountsTheRankedItems() {
        if (Connection == null) {
            Assert.Ignore("MS2_TEST_DATA_DB is not set");
        }
        using MetadataContext context = Scratch();

        (int items, int ranked) = MetadataSchemaCheck.ItemClientRanks(context);
        Assert.That(items, Is.GreaterThan(0));
        Assert.That(ranked, Is.GreaterThan(0).And.LessThanOrEqualTo(items));
        Assert.That(MetadataSchemaCheck.ClientRankWarning(items, ranked), Is.Null);
    }

    // The table an older ingest wrote: the same table without one column.
    [Test]
    public void StaleTables_NamesATableThatLacksAColumn() {
        if (Connection == null) {
            Assert.Ignore("MS2_TEST_DATA_DB is not set");
        }
        using MetadataContext context = Scratch();

        context.Database.ExecuteSqlRaw("ALTER TABLE `achievement` RENAME COLUMN `Locked` TO `LockedAway`");
        try {
            Assert.That(MetadataSchemaCheck.StaleTables(context), Is.EqualTo(new[] { "achievement" }));
        } finally {
            context.Database.ExecuteSqlRaw("ALTER TABLE `achievement` RENAME COLUMN `LockedAway` TO `Locked`");
        }
        Assert.That(MetadataSchemaCheck.StaleTables(context), Is.Empty);
    }
}
