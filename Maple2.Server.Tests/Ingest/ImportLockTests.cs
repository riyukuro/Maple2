using System;
using Maple2.File.Ingest.Helpers;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// One import a metadata database: the named MySQL lock. Needs a MySQL server, the one of MS2_TEST_GAME_DB; no database is
// made or read.
public class ImportLockTests {
    private static ImportLock? Take(string database, out string? problem) {
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (connection == null) {
            Assert.Ignore("the lock is MySQL's: set MS2_TEST_GAME_DB");
        }
        return ImportLock.Take(new MySqlConnectionStringBuilder(connection) { Database = string.Empty }.ConnectionString, database, out problem);
    }

    // A name no import uses, so that the tests of two trees on one server do not meet.
    private static string Database() => "ImportLockTests-" + Guid.NewGuid().ToString("N");

    [Test]
    public void ASecondImport_IsRefused_UntilTheFirstEnds() {
        string database = Database();
        using (ImportLock? first = Take(database, out string? problem)) {
            Assert.That(first, Is.Not.Null);
            Assert.That(problem, Is.Null);
            Assert.That(Take(database, out problem), Is.Null);
            Assert.That(problem, Does.Contain($"Another import is writing to the database {database}").And.Contain("nothing was changed"));
            // MySQL on Windows takes both for one database.
            Assert.That(Take(database.ToUpperInvariant(), out _), Is.Null);
        }
        using ImportLock? next = Take(database, out _);
        Assert.That(next, Is.Not.Null, "free with the first one's end");
    }

    [Test]
    public void AnotherDatabase_HasItsOwnLock() {
        using ImportLock? first = Take(Database(), out _);
        using ImportLock? other = Take(Database(), out _);
        Assert.That(first, Is.Not.Null);
        Assert.That(other, Is.Not.Null);
    }
}
