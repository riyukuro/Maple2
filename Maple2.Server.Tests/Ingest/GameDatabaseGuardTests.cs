using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.Database.Context;
using Maple2.File.Ingest.Helpers;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// The ingest never drops a database with characters. The ones with a database need MS2_TEST_GAME_DB.
[NonParallelizable]
public class GameDatabaseGuardTests {
    private static readonly string[] Names = ["DB_IP", "DB_PORT", "DB_USER", "DB_PASSWORD", "DATA_DB_NAME", "GAME_DB_NAME"];
    private Dictionary<string, string?> saved = [];

    [SetUp]
    public void SetUp() => saved = Names.ToDictionary(name => name, Environment.GetEnvironmentVariable);

    [TearDown]
    public void TearDown() {
        foreach ((string name, string? value) in saved) {
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    // data and game as in .env, the databases with characters, and what the setup offers.
    [TestCase("maple", "maple", "maple", "maple-data", "maple")] // one name, played on: its characters stay the game's
    [TestCase("maple", "MAPLE", "maple", "maple-data", "maple")]
    [TestCase("maple", "maple", "", "maple-data", "maple-game")] // one name, no characters: the half-made tables are in nobody's way
    [TestCase("maple", "maple", "maple,maple-data", "maple-data2", "maple")]
    [TestCase("maple", "game-server", "maple", "maple-data", "maple")] // the World read another name than the ingest
    [TestCase("maple", "game-server", "maple,game-server", "game-server-data", "game-server")] // both played on: the present one stays
    [TestCase("maple-data", "game-server", "game-server", "maple-data", "game-server")] // nothing wrong
    [TestCase(null, null, "", "maple-data", "game-server")]
    [TestCase(null, "maple-data", "maple-data", "maple-data-data", "maple-data")]
    [TestCase("game-server", null, "game-server", "game-server-data", "game-server")]
    public void TheOfferedNames_LoseNothing(string? data, string? game, string played, string newData, string newGame) {
        bool HasPlayers(string name) => played.Split(',').Contains(name, StringComparer.OrdinalIgnoreCase);
        (string Data, string Game) offer = GameDatabaseGuard.Suggest(data, game, HasPlayers);
        Assert.Multiple(() => {
            Assert.That(offer, Is.EqualTo((newData, newGame)));
            Assert.That(HasPlayers(offer.Data), Is.False);
            Assert.That(offer.Data, Is.Not.EqualTo(offer.Game).IgnoreCase);
        });
    }

    [Test]
    public void ALongName_StaysWithinMySqlsLength() {
        (string data, string game) = GameDatabaseGuard.Suggest(new string('a', 64), new string('a', 64), _ => false);
        Assert.That(data, Has.Length.LessThanOrEqualTo(64));
        Assert.That(game, Has.Length.LessThanOrEqualTo(64));
    }

    [Test]
    public void ADatabaseWithCharacters_IsRefused_AndLeftAsItIs() {
        string? connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        if (connection == null) {
            Assert.Ignore("the check reads MySQL: set MS2_TEST_GAME_DB");
        }
        var builder = new MySqlConnectionStringBuilder(connection);
        string name = $"maple2_Guard_`{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable("DB_IP", builder.Server);
        Environment.SetEnvironmentVariable("DB_PORT", builder.Port.ToString());
        Environment.SetEnvironmentVariable("DB_USER", builder.UserID);
        Environment.SetEnvironmentVariable("DB_PASSWORD", builder.Password);
        Environment.SetEnvironmentVariable("DATA_DB_NAME", name);
        Environment.SetEnvironmentVariable("GAME_DB_NAME", name + "g");
        builder.Database = "";
        using var server = new MySqlConnection(builder.ConnectionString);
        server.Open();
        string quoted = $"`{name.Replace("`", "``")}`";
        object? Run(string sql) {
            using MySqlCommand command = server.CreateCommand();
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
        (int Code, string Text) Check(string what) {
            var log = new StringWriter();
            return (SetupCheck.Run([what], log), log.ToString());
        }

        Assert.That(SetupCheck.MayIngest(TextWriter.Null), Is.True, "no database yet");
        Run($"CREATE DATABASE {quoted}");
        try {
            Assert.That(SetupCheck.MayIngest(TextWriter.Null), Is.True, "an empty database");
            Run($"CREATE TABLE {quoted}.`account` (`Id` bigint PRIMARY KEY)");
            Run($"CREATE TABLE {quoted}.`character` (`Id` bigint PRIMARY KEY)");
            Assert.That(SetupCheck.MayIngest(TextWriter.Null), Is.True, "tables without a row");
            Assert.That(Check("database").Code, Is.EqualTo(SetupCheck.Good));

            Run($"INSERT INTO {quoted}.`character` VALUES (1)");
            var log = new StringWriter();
            Assert.That(SetupCheck.MayIngest(log), Is.False);
            Assert.That(log.ToString(), Does.Contain($"set GAME_DB_NAME={name}").And.Contain(DatabaseSettings.TwoDatabases));
            Assert.That(Check("database").Code, Is.EqualTo(SetupCheck.Names));
            Assert.That(Check("names"), Is.EqualTo((SetupCheck.Good, $"DATA_DB_NAME={name}-data{Environment.NewLine}GAME_DB_NAME={name}{Environment.NewLine}")));

            // One name for both: found by the name alone, with or without characters.
            Environment.SetEnvironmentVariable("GAME_DB_NAME", name);
            Assert.That(SetupCheck.MayIngest(TextWriter.Null), Is.False);
            Assert.That(Check("database").Code, Is.EqualTo(SetupCheck.Names));
            Assert.That(Run($"SELECT COUNT(*) FROM {quoted}.`character`"), Is.EqualTo(1L));

            // On a server that takes names in any case, another case is the same database.
            Environment.SetEnvironmentVariable("GAME_DB_NAME", "other");
            Environment.SetEnvironmentVariable("DATA_DB_NAME", name.ToUpperInvariant());
            Assert.That(SetupCheck.MayIngest(TextWriter.Null), Is.EqualTo(Convert.ToInt32(Run("SELECT @@lower_case_table_names")) == 0));
        } finally {
            Run($"DROP DATABASE {quoted}");
        }
    }
}
