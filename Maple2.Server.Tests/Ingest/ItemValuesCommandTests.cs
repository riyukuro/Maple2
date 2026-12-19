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

    // A snapshot whose body changed after it was written is refused before any database is read.
    [Test]
    public void ChangedSnapshotBody_IsRefused() {
        string dir = Path.Combine(Path.GetTempPath(), $"itemvalues-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try {
            string body = "11300795\t{\"SlotMax\":1}\t{\"TransferType\":3}\n";
            string md5 = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(body))).ToLowerInvariant();
            string header = $"# item-values snapshot 2\t2026-01-01T00:00:00.0000000Z\t1\t{md5}\t{new string('0', 32)}\n";
            const string nowhere = "Server=127.0.0.1;Port=1;User ID=nobody;Password=x;Database=nothing;Connection Timeout=2";
            // The file as written passes its checks: the plan gets as far as the data db (none there).
            string good = Path.Combine(dir, "good.tsv");
            System.IO.File.WriteAllText(good, header + body);
            Assert.Throws<MySqlException>(() =>
                ItemValuesCommand.Plan(nowhere, nowhere, good, Path.Combine(dir, "good.jsonl"), false, false, new StringWriter()));

            string changed = Path.Combine(dir, "changed.tsv");
            System.IO.File.WriteAllText(changed, header + body.Replace("\"SlotMax\":1", "\"SlotMax\":2"));
            var ex = Assert.Throws<InvalidDataException>(() =>
                ItemValuesCommand.Plan(nowhere, nowhere, changed, Path.Combine(dir, "plan.jsonl"), false, false, new StringWriter()));
            Assert.That(ex!.Message, Does.Contain("body md5"));
            Assert.That(System.IO.File.Exists(Path.Combine(dir, "plan.jsonl")), Is.False);
        } finally {
            Directory.Delete(dir, true);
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
                     ["restore", "--log", "b.jsonl", "--other-game-db", "x"],
                     ["unknown"],
                 }) {
            var output = new StringWriter();
            Assert.That(ItemValuesCommand.Run(args, output), Is.EqualTo(2), string.Join(' ', args));
            Assert.That(output.ToString(), Does.StartWith("usage: item-values"));
        }
    }
}
