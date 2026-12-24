using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using MySqlConnector;

namespace Maple2.Server.Tests.Database;

// The database settings of .env: what is missing is named, one name for both databases is refused, and every value reaches
// the connection as it was written.
[NonParallelizable]
public class DatabaseSettingsTests {
    private static readonly string[] Names = ["DB_IP", "DB_PORT", "DB_USER", "DB_PASSWORD", "DATA_DB_NAME", "GAME_DB_NAME"];
    private Dictionary<string, string?> saved = [];

    [SetUp]
    public void SetUp() {
        saved = Names.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        Set("127.0.0.1", "3306", "root", "secret", "maple-data", "game-server");
    }

    [TearDown]
    public void TearDown() {
        foreach ((string name, string? value) in saved) {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static void Set(params string[] values) {
        for (int i = 0; i < Names.Length; i++) {
            Environment.SetEnvironmentVariable(Names[i], values[i]);
        }
    }

    [Test]
    public void AllSet_IsNoProblem() {
        Assert.That(DatabaseSettings.Problem(), Is.Null);
    }

    [TestCase("DB_IP")]
    [TestCase("DB_PORT")]
    [TestCase("DB_USER")]
    [TestCase("DB_PASSWORD")]
    [TestCase("DATA_DB_NAME")]
    [TestCase("GAME_DB_NAME")]
    public void AMissingSetting_IsNamed_WithWhatTheTwoDatabasesAre(string name) {
        Environment.SetEnvironmentVariable(name, null);
        string? problem = DatabaseSettings.Problem();
        Assert.That(problem, Does.StartWith($"Database connection information was not set: {name} has no value in .env"));
        Assert.That(problem, Does.EndWith(DatabaseSettings.TwoDatabases));
    }

    [Test]
    public void SeveralMissing_AreAllNamed() {
        Environment.SetEnvironmentVariable("DB_IP", null);
        Environment.SetEnvironmentVariable("GAME_DB_NAME", null);
        Assert.That(DatabaseSettings.Problem(), Does.Contain("DB_IP, GAME_DB_NAME have no value"));
    }

    [Test]
    public void ADatabaseThatIsNotAskedFor_MayBeMissing() {
        Environment.SetEnvironmentVariable("DATA_DB_NAME", null);
        Assert.That(new MySqlConnectionStringBuilder(DatabaseSettings.Connection(DatabaseSettings.GameVariable)).Database, Is.EqualTo("game-server"));
        Assert.That(() => DatabaseSettings.Connection(DatabaseSettings.DataVariable), Throws.ArgumentException.With.Message.Contains("DATA_DB_NAME has no value"));
    }

    [TestCase("maple")]
    [TestCase("MAPLE")]
    public void OneNameForBoth_IsRefused_ByEveryReader(string game) {
        Set("127.0.0.1", "3306", "root", "secret", "maple", game);
        Assert.That(DatabaseSettings.Problem(), Does.EndWith(DatabaseSettings.TwoDatabases));
        Assert.That(() => DatabaseSettings.Connection(DatabaseSettings.DataVariable), Throws.ArgumentException);
        Assert.That(() => DatabaseSettings.Connection(DatabaseSettings.GameVariable), Throws.ArgumentException);
        Assert.That(() => new Maple2.Server.World.Ms2ContextFactory().CreateDbContext([]), Throws.ArgumentException.With.Message.EndsWith(DatabaseSettings.TwoDatabases));
    }

    [Test]
    public void APortThatIsNoNumber_IsNamed() {
        Environment.SetEnvironmentVariable("DB_PORT", "33O6");
        Assert.That(DatabaseSettings.Problem(), Does.StartWith("DB_PORT '33O6'"));
    }

    [TestCase("a;b=c")]
    [TestCase("p;a\"ss 'w=o{r}d$#%^&")]
    [TestCase("'quoted'")]
    [TestCase("\"")]
    [TestCase(" spaces ")]
    public void APassword_ReachesTheConnectionAsItIs(string password) {
        Environment.SetEnvironmentVariable("DB_PASSWORD", password);
        var builder = new MySqlConnectionStringBuilder(DatabaseSettings.Connection(DatabaseSettings.DataVariable));
        Assert.Multiple(() => {
            Assert.That(builder.Password, Is.EqualTo(password));
            Assert.That(builder.Server, Is.EqualTo("127.0.0.1"));
            Assert.That(builder.Port, Is.EqualTo(3306));
            Assert.That(builder.UserID, Is.EqualTo("root"));
            Assert.That(builder.Database, Is.EqualTo("maple-data"));
            Assert.That(builder.OldGuids, Is.True);
            Assert.That(new MySqlConnectionStringBuilder(DatabaseSettings.ServerConnection()).Database, Is.Empty);
        });
    }
}
