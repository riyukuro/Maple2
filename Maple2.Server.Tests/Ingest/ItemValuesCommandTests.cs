using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.ItemValues;
using Maple2.Tools;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// The ingest loads .env over the environment (DotEnv.Load in Program.cs), so DATA_DB_NAME and GAME_DB_NAME are .env's
// whatever the shell sets; --data-db and --game-db name the database over both. Needs no database.
[NonParallelizable]
public class ItemValuesCommandTests {
    private static readonly string[] Variables = ["DB_IP", "DB_PORT", "DB_USER", "DB_PASSWORD", "DATA_DB_NAME", "GAME_DB_NAME"];

    [Test]
    public void DatabaseOption_WinsOverAConflictingDotEnv() {
        Dictionary<string, string?> saved = Variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        string dotenv = Path.Combine(Path.GetTempPath(), $"itemvalues-{Guid.NewGuid():N}.env");
        try {
            Environment.SetEnvironmentVariable("DATA_DB_NAME", "old_data");
            System.IO.File.WriteAllLines(dotenv, [
                "DB_IP=127.0.0.1", "DB_PORT=1", "DB_USER=nobody", "DB_PASSWORD=x", "DATA_DB_NAME=new_data", "GAME_DB_NAME=env_game",
            ]);
            DotEnv.Load(dotenv);

            string Database(string connection) => new MySqlConnectionStringBuilder(connection).Database;
            Assert.That(Database(ItemValuesCommand.ConnectionFor("DATA_DB_NAME", null)), Is.EqualTo("new_data"), ".env is set over the environment");
            Assert.That(Database(ItemValuesCommand.ConnectionFor("DATA_DB_NAME", "old_data")), Is.EqualTo("old_data"));
            Assert.That(Database(ItemValuesCommand.ConnectionFor("GAME_DB_NAME", null)), Is.EqualTo("env_game"));
            Assert.That(Database(ItemValuesCommand.ConnectionFor("GAME_DB_NAME", "real_game")), Is.EqualTo("real_game"));
        } finally {
            foreach ((string name, string? value) in saved) {
                Environment.SetEnvironmentVariable(name, value);
            }
            System.IO.File.Delete(dotenv);
        }
    }

    [Test]
    public void UnknownOrIncompleteOptions_PrintUsage() {
        foreach (string[] args in new[] {
                     new[] { "snapshot" },
                     ["snapshot", "a.tsv", "b.tsv"],
                     ["snapshot", "--data-db"],
                     ["snapshot", "--data", "x", "a.tsv"],
                     ["plan", "--snapshot", "a.tsv"],
                     ["plan", "--snapshot", "a.tsv", "--log", "b.jsonl", "extra"],
                     ["restore", "--log", "--write"],
                     ["restore", "b.jsonl"],
                     ["unknown"],
                 }) {
            var output = new StringWriter();
            Assert.That(ItemValuesCommand.Run(args, output), Is.EqualTo(2), string.Join(' ', args));
            Assert.That(output.ToString(), Does.StartWith("usage: item-values"));
        }
    }
}
