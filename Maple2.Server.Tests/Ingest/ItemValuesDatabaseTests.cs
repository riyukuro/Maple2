using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Maple2.Database.Context;
using Maple2.File.Ingest.ItemValues;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Maple2.Server.Tests.Ingest;

// The item-values migration end to end on a scratch MySQL server: the old rows are snapshotted, the data database is
// made again with the new rows (as an ingest that drops it), saved copies are seeded, then a dry run (no write), a
// write (the planned rows only, in one transaction) and a restore from the write's log, which gives the item table
// back byte for byte (CHECKSUM TABLE and a digest of every row). A restore leaves a row changed after the write.
// MS2_TEST_ITEM_VALUES_DB: a connection string without a database, to a server only for this test; it makes and
// drops the databases itemvalues_data and itemvalues_game. Without it the test calls Assert.Ignore.
[NonParallelizable]
public class ItemValuesDatabaseTests {
    private const string DataDatabase = "itemvalues_data";
    private const string GameDatabase = "itemvalues_game";
    private const int Armor = 11300795;   // bind on equip; the new row limits it to knights
    private const int Pants = 11400001;   // tradable with 2 trades -> bind on loot
    private const int Stack = 20001091;   // slot max 9999 -> 1
    private const int Outfit = 11500001;  // untradeable; socket id 0 -> 1002
    private const int Plain = 11600001;   // bind on loot, unchanged

    private static ItemMetadata Metadata(int id, TransferType type, int trades = 0, int slotMax = 1, int socketId = 0, JobCode[]? jobs = null) {
        var property = new ItemMetadataProperty(false, 0, slotMax, 1, 0, string.Empty, string.Empty, ItemTag.None, 0, 0, 0, 0, 0, trades,
            0, 0, 0, [], false, socketId, false, [], [], [], 0, 0);
        var limit = new ItemMetadataLimit(Gender.All, 0, type, 4, true, true, true, true, true, false, false, 0, jobs ?? [], []);
        return new ItemMetadata(id, id.ToString(), [], string.Empty, [], new ItemMetadataLife(0, 0), property, new ItemMetadataCustomize(0, 0), limit,
            null, null, [], null, null, null, null);
    }

    private static ItemMetadata[] OldRows => [
        Metadata(Armor, TransferType.BindOnEquip),
        Metadata(Pants, TransferType.Tradable, trades: 2),
        Metadata(Stack, TransferType.BindOnLoot, slotMax: 9999),
        Metadata(Outfit, TransferType.Untradeable),
        Metadata(Plain, TransferType.BindOnLoot),
    ];

    private static ItemMetadata[] NewRows => [
        Metadata(Armor, TransferType.BindOnEquip, jobs: [JobCode.Knight]),
        Metadata(Pants, TransferType.BindOnLoot, trades: 2),
        Metadata(Stack, TransferType.BindOnLoot, slotMax: 1),
        Metadata(Outfit, TransferType.Untradeable, socketId: 1002),
        Metadata(Plain, TransferType.BindOnLoot),
    ];

    private static void SeedData(string connection, IEnumerable<ItemMetadata> rows) {
        using var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options);
        context.Database.EnsureDeleted();
        context.Database.EnsureCreated();
        context.ItemMetadata.AddRange(rows);
        context.TableMetadata.Add(new TableMetadata {
            Name = TableNames.ITEM_SOCKET,
            Table = new ItemSocketTable(new Dictionary<int, IReadOnlyDictionary<int, ItemSocketMetadata>> {
                [1002] = new Dictionary<int, ItemSocketMetadata> { [0] = new(2, 2) },
            }),
        });
        context.SaveChanges();
    }

    private static Item Copy(ItemMetadata metadata, int rarity, TransferFlag flag, int trades, int amount = 1, ItemGroup group = ItemGroup.Default,
            ItemBinding? binding = null, ItemBinding? itemBinding = null) {
        var item = new Item(metadata, rarity, amount) { Group = group, Binding = itemBinding };
        item.Transfer = new ItemTransfer(flag, trades, 0, binding);
        return item;
    }

    private static (string Checksum, string Digest) Checksums(string connection) {
        using var db = new MySqlConnection(connection);
        db.Open();
        string checksum;
        using (var command = new MySqlCommand("CHECKSUM TABLE item EXTENDED", db))
        using (MySqlDataReader reader = command.ExecuteReader()) {
            reader.Read();
            checksum = reader.GetValue(1).ToString()!;
        }
        // Every column of every row, as the server prints it.
        string columns;
        using (var names = new MySqlCommand("SELECT GROUP_CONCAT(CONCAT('COALESCE(HEX(`', COLUMN_NAME, '`), ''-'')') ORDER BY ORDINAL_POSITION) "
                   + "FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = 'item'", db)) {
            columns = names.ExecuteScalar()!.ToString()!;
        }
        new MySqlCommand("SET SESSION group_concat_max_len = 67108864", db).ExecuteNonQuery();
        using var digest = new MySqlCommand($"SELECT MD5(GROUP_CONCAT(CONCAT_WS('|', {columns}) ORDER BY Id SEPARATOR ';')) FROM item", db);
        return (checksum, digest.ExecuteScalar()!.ToString()!);
    }

    private static List<JsonElement> Lines(string path) =>
        System.IO.File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    [Test]
    public void SnapshotPlanWriteRestore() {
        string? server = Environment.GetEnvironmentVariable("MS2_TEST_ITEM_VALUES_DB");
        if (string.IsNullOrEmpty(server)) {
            Assert.Ignore("MS2_TEST_ITEM_VALUES_DB is not set to a scratch MySQL server");
        }
        string data = $"{server};Database={DataDatabase};oldguids=true";
        string game = $"{server};Database={GameDatabase};oldguids=true";
        string dir = Path.Combine(Path.GetTempPath(), $"itemvalues-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var output = new StringWriter();
        try {
            // Before the re-ingest: the old rows, snapshotted to a file.
            SeedData(data, OldRows);
            string snapshot = Path.Combine(dir, "snapshot.tsv");
            Assert.That(ItemValuesCommand.Snapshot(data, snapshot, output), Is.Zero, output.ToString());
            Assert.Throws<IOException>(() => ItemValuesCommand.Snapshot(data, snapshot, output), "a snapshot is never overwritten");
            // The re-ingest drops the data database and writes the new rows.
            SeedData(data, NewRows);

            Dictionary<int, ItemMetadata> old = OldRows.ToDictionary(row => row.Id);
            long berserker, knight;
            var expected = new Dictionary<string, string>(); // name -> outcome
            var uids = new Dictionary<string, long>();
            using (var context = new Ms2Context(new DbContextOptionsBuilder().UseMySql(game, ServerVersion.AutoDetect(game)).Options)) {
                context.Database.EnsureDeleted();
                context.Database.EnsureCreated();
                Maple2.Database.Model.Account account = new Account { Username = "itemvalues" }!;
                context.Add(account);
                context.SaveChanges();
                Maple2.Database.Model.Character Character(string name, Job job) {
                    var character = new Character { AccountId = account.Id, Name = name, Job = job, Mastery = new Mastery() };
                    character.ReturnMaps.Push(2000062);
                    Maple2.Database.Model.Character model = character!;
                    context.Add(model);
                    context.SaveChanges();
                    return model;
                }
                berserker = Character("berserker", Job.Berserker).Id;
                knight = Character("knight", Job.Knight).Id;

                void Add(string name, long owner, Item item) {
                    Maple2.Database.Model.Item model = item!;
                    model.OwnerId = owner;
                    context.Add(model);
                    context.SaveChanges();
                    uids[name] = model.Id;
                }
                var binding = new ItemBinding(berserker, "berserker");
                // Changed: as the old rule made them.
                Add("armor-bag", berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0));
                Add("armor-knight", knight, Copy(old[Armor], 4, TransferFlag.Bind, 0, group: ItemGroup.Gear));
                Add("pants", knight, Copy(old[Pants], 4, TransferFlag.LimitTrade, 2));
                Add("outfit", knight, Copy(old[Outfit], 3, TransferFlag.None, 0));
                // Left.
                Add("armor-worn-bound", berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, group: ItemGroup.Gear, binding: binding));
                Add("armor-traded", berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade, 0));
                Add("pants-traded", knight, Copy(old[Pants], 4, TransferFlag.LimitTrade, 1));
                Add("pants-bound", berserker, Copy(old[Pants], 4, TransferFlag.LimitTrade, 2, itemBinding: binding));
                Add("stack", knight, Copy(old[Stack], 1, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, amount: 50));
                Add("plain", knight, Copy(old[Plain], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0));
            }
            (string Checksum, string Digest) before = Checksums(game);

            // Dry run: the log, nothing written.
            string dryLog = Path.Combine(dir, "dry.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, dryLog, true, false, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(before));
            Assert.Throws<IOException>(() => ItemValuesCommand.Plan(data, game, snapshot, dryLog, true, false, output), "a log is never overwritten");
            List<JsonElement> dry = Lines(dryLog);
            long[] Changed(List<JsonElement> lines) => lines.Where(line => line.GetProperty("kind").GetString() == "change")
                .Select(line => line.GetProperty("uid").GetInt64()).Order().ToArray();
            var changed = new[] { "armor-bag", "armor-knight", "pants", "outfit" }.Select(name => uids[name]).Order().ToArray();
            Assert.That(Changed(dry), Is.EqualTo(changed));
            var left = dry.Where(line => line.GetProperty("kind").GetString() == "leave")
                .Select(line => (line.GetProperty("reason").GetString(), line.GetProperty("uid").GetInt64())).OrderBy(entry => entry.Item2).ToArray();
            Assert.That(left, Is.EquivalentTo(new[] {
                (ItemValuesPlan.JobLimit, uids["armor-worn-bound"]),
                (ItemValuesPlan.Bound, uids["armor-worn-bound"]),
                (ItemValuesPlan.Changed, uids["armor-traded"]),
                (ItemValuesPlan.Changed, uids["pants-traded"]),
                (ItemValuesPlan.Bound, uids["pants-bound"]),
                (ItemValuesPlan.OverCap, uids["stack"]),
            }));
            Assert.That(dry.Any(line => line.GetProperty("kind").GetString() == "change" && line.GetProperty("uid").GetInt64() == uids["plain"]), Is.False);

            // Write: the same rows, committed.
            string writeLog = Path.Combine(dir, "write.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, writeLog, true, true, output), Is.Zero, output.ToString());
            List<JsonElement> written = Lines(writeLog);
            Assert.That(Changed(written), Is.EqualTo(changed));
            JsonElement result = written.Single(line => line.GetProperty("kind").GetString() == "result");
            Assert.That((result.GetProperty("committed").GetBoolean(), result.GetProperty("updated").GetInt32()), Is.EqualTo((true, 4)));
            (string Checksum, string Digest) after = Checksums(game);
            Assert.That(after.Digest, Is.Not.EqualTo(before.Digest));
            using (var db = new MySqlConnection(game)) {
                db.Open();
                string Column(string column, long uid) =>
                    new MySqlCommand($"SELECT {column} FROM item WHERE Id = {uid}", db).ExecuteScalar()?.ToString() ?? "NULL";
                Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["armor-bag"]), Is.EqualTo("[24, 1]"));
                Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["armor-knight"]), Is.EqualTo("[24, 1]"));
                Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["pants"]), Is.EqualTo("[24, 2]"));
                Assert.That(Column("JSON_EXTRACT(Socket, '$.MaxSlots')", uids["outfit"]), Is.EqualTo("2"));
                Assert.That(Column("JSON_LENGTH(Socket, '$.Sockets')", uids["outfit"]), Is.EqualTo("2"));
                Assert.That(Column("JSON_EXTRACT(Transfer, '$.NoSocketTransfer')", uids["outfit"]), Is.EqualTo("true"));
            }
            // A second plan finds nothing more to change.
            string againLog = Path.Combine(dir, "again.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, againLog, true, false, output), Is.Zero, output.ToString());
            Assert.That(Changed(Lines(againLog)), Is.Empty);
            Assert.That(Lines(againLog).Count(line => line.GetProperty("kind").GetString() == "leave"), Is.EqualTo(left.Length), "the copies written are not logged again");

            // Restore: a dry run's log is refused (it wrote nothing), a dry run writes nothing, the write gives every row
            // back byte for byte.
            Assert.That(ItemValuesCommand.Restore(game, dryLog, true, output), Is.EqualTo(1), output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(after));
            Assert.That(ItemValuesCommand.Restore(game, writeLog, false, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(after));
            Assert.That(ItemValuesCommand.Restore(game, writeLog, true, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(before));

            // A row the game changed after the write is not restored over.
            string secondLog = Path.Combine(dir, "second.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, secondLog, true, true, output), Is.Zero, output.ToString());
            using (var db = new MySqlConnection(game)) {
                db.Open();
                new MySqlCommand($"UPDATE item SET Transfer = JSON_SET(Transfer, '$.RemainTrades', 0) WHERE Id = {uids["pants"]}", db).ExecuteNonQuery();
            }
            Assert.That(ItemValuesCommand.Restore(game, secondLog, true, output), Is.Zero, output.ToString());
            using (var db = new MySqlConnection(game)) {
                db.Open();
                Assert.That(new MySqlCommand($"SELECT JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades') FROM item WHERE Id = {uids["pants"]}", db).ExecuteScalar(),
                    Is.EqualTo("[24, 0]"));
                Assert.That(new MySqlCommand($"SELECT JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades') FROM item WHERE Id = {uids["armor-bag"]}", db).ExecuteScalar(),
                    Is.EqualTo("[14]"));
            }
            TestContext.Out.WriteLine(output.ToString());
            TestContext.Out.WriteLine($"checksum before {before.Checksum} {before.Digest}, after write {after.Checksum} {after.Digest}");
        } finally {
            Directory.Delete(dir, true);
        }
    }
}
