using System;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Server.World;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Maple2.Server.Tests.World;

// The World compares its build's migrations with the ones the game database has had before it starts.
public class MigrationCheckTests {
    [Test]
    public void SameMigrations_SaysNothing() {
        MigrationCheck check = MigrationCheck.Compare(["20240101000000_A", "20240102000000_B"], ["20240102000000_B", "20240101000000_A"]);
        Assert.That(check, Is.EqualTo(new MigrationCheck(null, null)));
    }

    [Test]
    public void DatabaseBehind_NamesThePendingOnes() {
        MigrationCheck check = MigrationCheck.Compare(["20240101000000_A", "20240102000000_B", "20240103000000_C"], ["20240101000000_A"]);
        Assert.Multiple(() => {
            Assert.That(check.Pending, Does.Contain("lacks 2").And.Contain("20240102000000_B, 20240103000000_C").And.Not.Contain("_A"));
            Assert.That(check.Newer, Is.Null);
        });
    }

    [Test]
    public void DatabaseAhead_NamesTheUnknownOnes() {
        MigrationCheck check = MigrationCheck.Compare(["20240101000000_A"], ["20240101000000_A", "20240102000000_B"]);
        Assert.Multiple(() => {
            Assert.That(check.Newer, Does.Contain("newer than this build").And.Contain("20240102000000_B").And.Not.Contain("_A"));
            Assert.That(check.Pending, Is.Null);
        });
    }

    // Another branch's database: both.
    [Test]
    public void BothWays_SaysBoth() {
        MigrationCheck check = MigrationCheck.Compare(["1_A", "2_B"], ["1_A", "2_C"]);
        Assert.That(check.Pending, Does.Contain("2_B"));
        Assert.That(check.Newer, Does.Contain("2_C"));
    }

    // An empty database lacks them all: the first, the last and the count.
    [Test]
    public void ManyNames_AreShortened() {
        string[] known = MigrationCheck.Known().Order().ToArray();
        Assume.That(known, Has.Length.GreaterThan(100));
        string pending = MigrationCheck.Compare(known, []).Pending!;
        Assert.That(pending, Does.Contain($"lacks {known.Length}").And.Contain(known[0]).And.Contain(known[^1]).And.Not.Contain(known[50]));
    }

    // As the World asks it: a database with no history lacks all, then with all but the last one and one of its own.
    [Test]
    public void Of_ReadsTheDatabasesHistory() {
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (connection == null) {
            Assert.Ignore("the history is a MySQL table: set MS2_TEST_GAME_DB");
        }
        // A name of its own: two runs of the tests may use one server at the same time.
        string name = $"maple2_migration_check_{Guid.NewGuid():N}";
        string own = new MySqlConnectionStringBuilder(connection) { Database = name }.ConnectionString;
        using var context = new Ms2Context(new DbContextOptionsBuilder().UseMySql(own, ServerVersion.AutoDetect(connection)).Options);
        string[] known = MigrationCheck.Known().Order(StringComparer.Ordinal).ToArray();
        Assert.That(MigrationCheck.Of(context).Pending, Does.Contain($"lacks {known.Length}"), "no database");
        using var server = new MySqlConnection(new MySqlConnectionStringBuilder(connection) { Database = "" }.ConnectionString);
        server.Open();
        void Run(string sql) {
            using MySqlCommand command = server.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
        Run($"CREATE DATABASE `{name}`");
        try {
            Assert.That(MigrationCheck.Of(context).Pending, Does.Contain($"lacks {known.Length}"), "an empty database");
            Run($"CREATE TABLE `{name}`.`__EFMigrationsHistory` (`MigrationId` varchar(150) PRIMARY KEY, `ProductVersion` varchar(32) NOT NULL)");
            string rows = string.Join(",", known.SkipLast(1).Append("20990101000000_Later").Select(id => $"('{id}','7.0.0')"));
            Run($"INSERT INTO `{name}`.`__EFMigrationsHistory` VALUES {rows}");
            MigrationCheck check = MigrationCheck.Of(context);
            Assert.That(check.Pending, Does.Contain($"lacks 1 migration(s) of this build: {known[^1]}."));
            Assert.That(check.Newer, Does.Contain("20990101000000_Later"));
        } finally {
            Run($"DROP DATABASE `{name}`");
        }
    }
}
