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
// back byte for byte (CHECKSUM TABLE and a digest of every row, of the item and the personal shop entry tables). A
// restore leaves a row changed after the write. The fallback (a snapshot of an older data database named with
// --data-db while .env names the new one) runs through the command line entry.
// MS2_TEST_ITEM_VALUES_DB: a connection string without a database, to a server only for this test; it makes and
// drops the databases itemvalues_data, itemvalues_old and itemvalues_game. Without it the test calls Assert.Ignore.
[NonParallelizable]
public class ItemValuesDatabaseTests {
    private const string DataDatabase = "itemvalues_data";
    private const string GameDatabase = "itemvalues_game";
    private const string OldDatabase = "itemvalues_old";
    private const string ShopTable = "`character-shop-item-data`";
    private const int Armor = 11300795;   // bind on equip; the new row limits it to knights
    private const int Pants = 11400001;   // tradable with 2 trades -> bind on loot
    private const int Stack = 20001091;   // slot max 9999 -> 1
    private const int Outfit = 11500001;  // untradeable; socket id 0 -> 1002
    private const int Plain = 11600001;   // bind on loot, unchanged
    private const int Ring = 11200777;    // tradable with 1 trade, the same row before and after (the rule changed: 4 at any count)
    private const int Cuff = 11200778;    // untradeable with 1 trade in its data (the rule changed: 0 at any count)

    private static ItemMetadata Metadata(int id, TransferType type, int trades = 0, int slotMax = 1, int socketId = 0, JobCode[]? jobs = null,
            int glamorForges = 0) {
        var property = new ItemMetadataProperty(false, 0, slotMax, 1, 0, string.Empty, string.Empty, ItemTag.None, 0, 0, 0, 0, 0, trades,
            0, 0, 0, [], false, socketId, false, [], [], [], 0, 0);
        var limit = new ItemMetadataLimit(Gender.All, 0, type, 4, true, true, true, true, true, false, false, glamorForges, jobs ?? [], []);
        return new ItemMetadata(id, id.ToString(), [], string.Empty, [], new ItemMetadataLife(0, 0), property, new ItemMetadataCustomize(0, 0), limit,
            null, null, [], null, null, null, null);
    }

    private static ItemMetadata[] OldRows => [
        Metadata(Armor, TransferType.BindOnEquip),
        Metadata(Pants, TransferType.Tradable, trades: 2),
        Metadata(Stack, TransferType.BindOnLoot, slotMax: 9999),
        Metadata(Outfit, TransferType.Untradeable),
        Metadata(Plain, TransferType.BindOnLoot),
        Metadata(Ring, TransferType.Tradable, trades: 1),
        Metadata(Cuff, TransferType.Untradeable, trades: 1),
    ];

    private static ItemMetadata[] NewRows => [
        Metadata(Armor, TransferType.BindOnEquip, jobs: [JobCode.Knight]),
        Metadata(Pants, TransferType.BindOnLoot, trades: 2),
        Metadata(Stack, TransferType.BindOnLoot, slotMax: 1),
        Metadata(Outfit, TransferType.Untradeable, socketId: 1002),
        Metadata(Plain, TransferType.BindOnLoot),
        Metadata(Ring, TransferType.Tradable, trades: 1),
        Metadata(Cuff, TransferType.Untradeable, trades: 1),
    ];

    private static void SeedData(string connection, IEnumerable<ItemMetadata> rows, byte socketSlots = 2) {
        using var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options);
        context.Database.EnsureDeleted();
        context.Database.EnsureCreated();
        context.ItemMetadata.AddRange(rows);
        context.TableMetadata.Add(new TableMetadata {
            Name = TableNames.ITEM_SOCKET,
            Table = new ItemSocketTable(new Dictionary<int, IReadOnlyDictionary<int, ItemSocketMetadata>> {
                [1002] = new Dictionary<int, ItemSocketMetadata> { [0] = new(socketSlots, socketSlots) },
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

    private static (string Checksum, string Digest, string ShopChecksum, string ShopDigest) Checksums(string connection) {
        (string checksum, string digest) = Checksums(connection, "item", "Id");
        (string shopChecksum, string shopDigest) = Checksums(connection, "character-shop-item-data", "OwnerId, ShopId, ShopItemId");
        return (checksum, digest, shopChecksum, shopDigest);
    }

    private static (string Checksum, string Digest) Checksums(string connection, string table, string order) {
        using var db = new MySqlConnection(connection);
        db.Open();
        string checksum;
        using (var command = new MySqlCommand($"CHECKSUM TABLE `{table}` EXTENDED", db))
        using (MySqlDataReader reader = command.ExecuteReader()) {
            reader.Read();
            checksum = reader.GetValue(1).ToString()!;
        }
        // Every column of every row, as the server prints it.
        string columns;
        using (var names = new MySqlCommand($"SELECT GROUP_CONCAT(CONCAT('COALESCE(HEX(`', COLUMN_NAME, '`), ''-'')') ORDER BY ORDINAL_POSITION) "
                   + $"FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = '{table}'", db)) {
            columns = names.ExecuteScalar()!.ToString()!;
        }
        new MySqlCommand("SET SESSION group_concat_max_len = 67108864", db).ExecuteNonQuery();
        using var digest = new MySqlCommand($"SELECT MD5(GROUP_CONCAT(CONCAT_WS('|', {columns}) ORDER BY {order} SEPARATOR ';')) FROM `{table}`", db);
        return (checksum, digest.ExecuteScalar()!.ToString()!);
    }

    private static List<JsonElement> Lines(string path) =>
        System.IO.File.ReadAllLines(path).Select(line => JsonDocument.Parse(line).RootElement.Clone()).ToList();

    private static string Kind(JsonElement line) => line.GetProperty("kind").GetString()!;

    private static bool HasShop(JsonElement line) => line.TryGetProperty("shopId", out _);

    private static string Body(string snapshot) => string.Join("\n", System.IO.File.ReadLines(snapshot).Skip(1));

    private static string[] Header(string snapshot) => System.IO.File.ReadLines(snapshot).First().Split('\t');

    [Test]
    public void SnapshotPlanWriteRestore() {
        string? server = Environment.GetEnvironmentVariable("MS2_TEST_ITEM_VALUES_DB");
        if (string.IsNullOrEmpty(server)) {
            Assert.Ignore("MS2_TEST_ITEM_VALUES_DB is not set to a scratch MySQL server");
        }
        string data = $"{server};Database={DataDatabase};oldguids=true";
        string game = $"{server};Database={GameDatabase};oldguids=true";
        string oldData = $"{server};Database={OldDatabase};oldguids=true";
        string dir = Path.Combine(Path.GetTempPath(), $"itemvalues-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        string[] variables = ["DB_IP", "DB_PORT", "DB_USER", "DB_PASSWORD", "DATA_DB_NAME", "GAME_DB_NAME"];
        Dictionary<string, string?> saved = variables.ToDictionary(name => name, Environment.GetEnvironmentVariable);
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
                void Shop(int shopItemId, long owner, Item item) {
                    context.Add(new Maple2.Database.Model.Shop.CharacterShopItemData {
                        ShopId = 1, ShopItemId = shopItemId, OwnerId = owner, StockPurchased = 1, Item = item!,
                    });
                    context.SaveChanges();
                }
                var binding = new ItemBinding(berserker, "berserker");
                // Changed: as the old rule made them.
                Add("armor-bag", berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0));
                Add("armor-knight", knight, Copy(old[Armor], 4, TransferFlag.Bind, 0, group: ItemGroup.Gear));
                Add("pants", knight, Copy(old[Pants], 4, TransferFlag.LimitTrade, 2));
                Add("outfit", knight, Copy(old[Outfit], 3, TransferFlag.None, 0));
                // A tradable ring as made (16, 1 trade) and used up (16, 0), and an untradeable cuff as made (16, 1).
                Add("ring", knight, Copy(old[Ring], 4, TransferFlag.LimitTrade, 1));
                Add("ring-used", knight, Copy(old[Ring], 4, TransferFlag.LimitTrade, 0));
                Add("cuff", knight, Copy(old[Cuff], 4, TransferFlag.LimitTrade, 1));
                Shop(1, berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0));
                // Left.
                Add("armor-worn-bound", berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, group: ItemGroup.Gear, binding: binding));
                Add("armor-traded", berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade, 0));
                Add("pants-traded", knight, Copy(old[Pants], 4, TransferFlag.LimitTrade, 1));
                Add("pants-bound", berserker, Copy(old[Pants], 4, TransferFlag.LimitTrade, 2, itemBinding: binding));
                Add("stack", knight, Copy(old[Stack], 1, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, amount: 50));
                Add("plain", knight, Copy(old[Plain], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0));
                Shop(2, knight, Copy(old[Pants], 4, TransferFlag.LimitTrade, 1));
                // A shop copy bound to its owner (the Item JSON's own Binding member) is left, as an item row is.
                Shop(3, berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, itemBinding: binding));
                // Read at its rarity (3: made tradable), not its amount (5: made bound, so it would look changed).
                Shop(4, berserker, Copy(old[Armor], 3, TransferFlag.Bind | TransferFlag.Trade | TransferFlag.Split, 0, amount: 5));
            }
            var names = uids.ToDictionary(entry => entry.Value, entry => entry.Key);
            string Name(JsonElement line) => HasShop(line)
                ? $"shop {line.GetProperty("shopId").GetInt32()}/{line.GetProperty("shopItemId").GetInt32()}"
                : names[line.GetProperty("uid").GetInt64()];
            (string, string)[] Entries(List<JsonElement> lines, string kind) => lines.Where(line => Kind(line) == kind)
                .Select(line => (line.GetProperty("reason").GetString()!, Name(line))).ToArray();
            string[] Changed(List<JsonElement> lines) => lines.Where(line => Kind(line) is "change" or "shop-change")
                .Select(line => $"{Kind(line)} {Name(line)}").Order().ToArray();
            var before = Checksums(game);

            // Dry run: the log, nothing written.
            string dryLog = Path.Combine(dir, "dry.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, dryLog, true, false, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(before));
            Assert.Throws<IOException>(() => ItemValuesCommand.Plan(data, game, snapshot, dryLog, true, false, output), "a log is never overwritten");
            List<JsonElement> dry = Lines(dryLog);
            string[] changed = ["change armor-bag", "change armor-knight", "change cuff", "change outfit", "change pants", "change ring", "change ring-used", "shop-change shop 1/1", "shop-change shop 1/4"];
            Assert.That(Changed(dry), Is.EqualTo(changed));
            (string, string)[] left = Entries(dry, "leave");
            Assert.That(left, Is.EquivalentTo(new[] {
                (ItemValuesPlan.Bound, "armor-worn-bound"),
                (ItemValuesPlan.Changed, "armor-traded"),
                (ItemValuesPlan.Changed, "pants-traded"),
                (ItemValuesPlan.Bound, "pants-bound"),
                (ItemValuesPlan.Changed, "shop 1/2"),
                (ItemValuesPlan.Bound, "shop 1/3"),
            }));
            Assert.That(Entries(dry, "logged"), Is.EquivalentTo(new[] {
                (ItemValuesPlan.JobLimit, "armor-worn-bound"),
                (ItemValuesPlan.OverCap, "stack"),
            }));
            JsonElement summary = dry.Single(line => Kind(line) == "summary");
            Assert.That((summary.GetProperty("changes").GetInt32(), summary.GetProperty("shopChanges").GetInt32(), summary.GetProperty("transfer").GetInt32(),
                summary.GetProperty("sockets").GetInt32(), summary.GetProperty("socketTransfer").GetInt32()), Is.EqualTo((9, 2, 8, 1, 1)));
            JsonElement header = dry.First();
            Assert.That((header.GetProperty("dataDb").GetString(), header.GetProperty("gameDb").GetString(), header.GetProperty("snapshotMd5").GetString()),
                Is.EqualTo((DataDatabase, GameDatabase, Header(snapshot)[3])));

            // Write: the same rows, committed.
            string writeLog = Path.Combine(dir, "write.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, writeLog, true, true, output), Is.Zero, output.ToString());
            List<JsonElement> written = Lines(writeLog);
            Assert.That(Changed(written), Is.EqualTo(changed));
            JsonElement result = written.Single(line => Kind(line) == "result");
            Assert.That((result.GetProperty("committed").GetBoolean(), result.GetProperty("updated").GetInt32()), Is.EqualTo((true, 9)));
            var after = Checksums(game);
            Assert.That(after.Digest, Is.Not.EqualTo(before.Digest));
            Assert.That(after.ShopDigest, Is.Not.EqualTo(before.ShopDigest));
            string Scalar(string sql) {
                using var db = new MySqlConnection(game);
                db.Open();
                object? value = new MySqlCommand(sql, db).ExecuteScalar();
                return value is null or DBNull ? "NULL" : value.ToString()!;
            }
            string Column(string column, long uid) => Scalar($"SELECT {column} FROM item WHERE Id = {uid}");
            string ShopColumn(string column, int shopItemId) => Scalar($"SELECT {column} FROM {ShopTable} WHERE ShopId = 1 AND ShopItemId = {shopItemId}");
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["armor-bag"]), Is.EqualTo("[24, 1]"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["armor-knight"]), Is.EqualTo("[24, 1]"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["pants"]), Is.EqualTo("[24, 2]"));
            // The remaining trades are left out of the stored JSON at 0, so only the flag is read for the used-up ring.
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag')", uids["ring"]), Is.EqualTo("6"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.RemainTrades')", uids["ring"]), Is.EqualTo("1"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag')", uids["ring-used"]), Is.EqualTo("6"));
            // A flag of 0 is left out of the stored JSON too.
            Assert.That(Column("COALESCE(JSON_EXTRACT(Transfer, '$.Flag'), 0)", uids["cuff"]), Is.EqualTo("0"));
            Assert.That(Column("JSON_EXTRACT(Socket, '$.MaxSlots')", uids["outfit"]), Is.EqualTo("2"));
            Assert.That(Column("JSON_LENGTH(Socket, '$.Sockets')", uids["outfit"]), Is.EqualTo("2"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.NoSocketTransfer')", uids["outfit"]), Is.EqualTo("true"));
            Assert.That(ShopColumn("JSON_EXTRACT(Item, '$.Transfer.Flag', '$.Transfer.RemainTrades')", 1), Is.EqualTo("[24, 1]"));
            Assert.That(ShopColumn("JSON_EXTRACT(Item, '$.Transfer.Flag', '$.Transfer.RemainTrades')", 4), Is.EqualTo("[24, 1]"));
            Assert.That(ShopColumn("JSON_EXTRACT(Item, '$.Transfer.Flag')", 3), Is.EqualTo("14"), "the bound shop copy");
            // A second plan finds nothing more to change.
            string againLog = Path.Combine(dir, "again.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, againLog, true, false, output), Is.Zero, output.ToString());
            Assert.That(Changed(Lines(againLog)), Is.Empty);
            Assert.That(Entries(Lines(againLog), "leave"), Is.EquivalentTo(left), "the copies written are not logged again");

            // Restore: a dry run's log, a rolled-back write's and a write's without its result line are refused (they
            // wrote nothing or are not known to have); a dry run writes nothing; the write gives every row back byte
            // for byte.
            Assert.That(ItemValuesCommand.Restore(game, dryLog, true, output), Is.EqualTo(1), output.ToString());
            string[] writeLines = System.IO.File.ReadAllLines(writeLog);
            string noResult = Path.Combine(dir, "no-result.jsonl");
            System.IO.File.WriteAllLines(noResult, writeLines.Where(line => !line.Contains("\"kind\":\"result\"")));
            Assert.That(ItemValuesCommand.Restore(game, noResult, true, output), Is.EqualTo(1), output.ToString());
            string rolledBack = Path.Combine(dir, "rolled-back.jsonl");
            System.IO.File.WriteAllLines(rolledBack, writeLines.Select(line => line.Replace("\"committed\":true", "\"committed\":false")));
            Assert.That(ItemValuesCommand.Restore(game, rolledBack, true, output), Is.EqualTo(1), output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(after));

            // A log is put back only on the game db it was written on: same name and same mysql server. Item and owner
            // ids repeat across servers, so a row matches on its id, its owner and the values the write left.
            string serverUuid = written.First().GetProperty("serverUuid").GetString()!;
            Assert.That(serverUuid, Is.Not.Empty);
            string Variant(string name, Func<string, string> edit) {
                string path = Path.Combine(dir, name);
                System.IO.File.WriteAllLines(path, writeLines.Select(edit));
                return path;
            }
            string otherName = Variant("other-name.jsonl", line => line.Replace($"\"gameDb\":\"{GameDatabase}\"", "\"gameDb\":\"other_game\""));
            string otherServer = Variant("other-server.jsonl", line => line.Replace(serverUuid, "00000000-0000-0000-0000-000000000000"));
            string noServer = Variant("no-server.jsonl", line => line.Replace($",\"serverUuid\":\"{serverUuid}\"", ""));
            foreach (string path in new[] { otherName, otherServer, noServer }) {
                var refused = new StringWriter();
                Assert.That(ItemValuesCommand.Restore(game, path, true, refused), Is.EqualTo(1), refused.ToString());
                Assert.That(refused.ToString(), Does.Contain("refused (--other-game-db"));
            }
            Assert.That(Checksums(game), Is.EqualTo(after));
            // The armor-bag change under another owner id: --other-game-db takes the log, the row is not that owner's.
            string armorBag = writeLines.Single(line => line.Contains("\"kind\":\"change\"") && line.Contains($"\"uid\":{uids["armor-bag"]},"));
            string otherOwner = Path.Combine(dir, "other-owner.jsonl");
            System.IO.File.WriteAllLines(otherOwner, [
                writeLines.First().Replace($"\"gameDb\":\"{GameDatabase}\"", "\"gameDb\":\"other_game\""),
                armorBag.Replace($"\"owner\":{berserker},", "\"owner\":999999,"),
                writeLines.Last(),
            ]);
            Assert.That(armorBag, Does.Contain($"\"owner\":{berserker},"));
            foreach (bool write in new[] { false, true }) {
                var moved = new StringWriter();
                Assert.That(ItemValuesCommand.Restore(game, otherOwner, write, moved, otherGameDb: true), Is.Zero, moved.ToString());
                Assert.That(moved.ToString(), Does.Contain($"1 logged changes (0 shop entries), 0 {(write ? "restored" : "to restore")}, 1 changed since or gone"));
            }
            Assert.That(Checksums(game), Is.EqualTo(after));
            Assert.That(ItemValuesCommand.Restore(game, writeLog, false, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(after));
            Assert.That(ItemValuesCommand.Restore(game, writeLog, true, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(before));

            // A row or shop entry the game changed after the write is not restored over.
            string secondLog = Path.Combine(dir, "second.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, secondLog, true, true, output), Is.Zero, output.ToString());
            Scalar($"UPDATE item SET Transfer = JSON_SET(Transfer, '$.RemainTrades', 0) WHERE Id = {uids["pants"]}");
            Scalar($"UPDATE {ShopTable} SET Item = JSON_SET(Item, '$.Transfer.RemainTrades', 0) WHERE ShopId = 1 AND ShopItemId = 1");
            // Its socket changed, its transfer still the written one.
            Scalar($"UPDATE {ShopTable} SET Item = JSON_SET(Item, '$.Socket', CAST('{{\"MaxSlots\":1}}' AS JSON)) WHERE ShopId = 1 AND ShopItemId = 4");
            var partial = new StringWriter();
            Assert.That(ItemValuesCommand.Restore(game, secondLog, true, partial), Is.Zero, partial.ToString());
            Assert.That(partial.ToString(), Does.Contain("9 logged changes (2 shop entries), 6 restored, 3 changed since or gone"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["pants"]), Is.EqualTo("[24, 0]"));
            Assert.That(Column("JSON_EXTRACT(Transfer, '$.Flag', '$.RemainTrades')", uids["armor-bag"]), Is.EqualTo("[14]"));
            Assert.That(ShopColumn("JSON_EXTRACT(Item, '$.Transfer.Flag', '$.Transfer.RemainTrades')", 1), Is.EqualTo("[24, 0]"));
            Assert.That(ShopColumn("JSON_EXTRACT(Item, '$.Transfer.Flag', '$.Transfer.RemainTrades', '$.Socket.MaxSlots')", 4), Is.EqualTo("[24, 1, 1]"));

            // The fallback through the command line entry, as the ingest runs it: .env (loaded over the environment)
            // names the re-ingested data database and a game database that is not there; the options win.
            var connection = new MySqlConnectionStringBuilder(server);
            string dotenv = Path.Combine(dir, ".env");
            System.IO.File.WriteAllLines(dotenv, [
                $"DB_IP={connection.Server}", $"DB_PORT={connection.Port}", $"DB_USER={connection.UserID}", $"DB_PASSWORD={connection.Password}",
                $"DATA_DB_NAME={DataDatabase}", "GAME_DB_NAME=itemvalues_not_there",
            ]);
            Maple2.Tools.DotEnv.Load(dotenv);
            // An older data database from a dump of the item table alone: the itemsocket table comes from --socket-db.
            SeedData(oldData, OldRows);
            using (var db = new MySqlConnection(oldData)) {
                db.Open();
                new MySqlCommand("DROP TABLE `table`", db).ExecuteNonQuery();
            }
            string oldSnapshot = Path.Combine(dir, "old.tsv");
            var cli = new StringWriter();
            Assert.That(ItemValuesCommand.Run(["snapshot", "--data-db", OldDatabase, oldSnapshot], cli), Is.EqualTo(1), cli.ToString());
            Assert.That(System.IO.File.Exists(oldSnapshot), Is.False);
            cli = new StringWriter();
            Assert.That(ItemValuesCommand.Run(["snapshot", "--data-db", OldDatabase, "--socket-db", DataDatabase, oldSnapshot], cli),
                Is.Zero, cli.ToString());
            Assert.That(cli.ToString(), Does.StartWith($"item-values: data db {OldDatabase} @ {connection.Server}:{connection.Port}, itemsocket table from {DataDatabase}"));
            Assert.That(Body(oldSnapshot), Is.EqualTo(Body(snapshot)));
            Assert.That(Header(oldSnapshot)[3..], Is.EqualTo(Header(snapshot)[3..]), "body and itemsocket md5");
            // Without --data-db the snapshot is of the re-ingested data: the plan refuses it unless --same-data.
            string newSnapshot = Path.Combine(dir, "new.tsv");
            cli = new StringWriter();
            Assert.That(ItemValuesCommand.Run(["snapshot", newSnapshot], cli), Is.Zero, cli.ToString());
            Assert.That(cli.ToString(), Does.StartWith($"item-values: data db {DataDatabase} @"));
            string sameLog = Path.Combine(dir, "same.jsonl");
            cli = new StringWriter();
            Assert.That(ItemValuesCommand.Run(["plan", "--snapshot", newSnapshot, "--log", sameLog, "--game-db", GameDatabase], cli),
                Is.EqualTo(1), cli.ToString());
            Assert.That(cli.ToString(), Does.Contain("0 item rows differ"));
            Assert.That(System.IO.File.Exists(sameLog), Is.False);
            cli = new StringWriter();
            Assert.That(ItemValuesCommand.Run(["plan", "--snapshot", newSnapshot, "--log", sameLog, "--game-db", GameDatabase, "--same-data"], cli),
                Is.Zero, cli.ToString());
            // The old snapshot plans against .env's data database and the named game database.
            string cliLog = Path.Combine(dir, "cli.jsonl");
            cli = new StringWriter();
            Assert.That(ItemValuesCommand.Run(["plan", "--snapshot", oldSnapshot, "--log", cliLog, "--sockets", "--game-db", GameDatabase], cli),
                Is.Zero, cli.ToString());
            Assert.That(cli.ToString(), Does.StartWith($"item-values: data db {DataDatabase} @ {connection.Server}:{connection.Port}, game db {GameDatabase} @"));
            Assert.That(cli.ToString(), Does.Contain("4 item rows differ"));
            Assert.That(Changed(Lines(cliLog)), Is.EqualTo(new[] { "change armor-bag", "change armor-knight", "change cuff", "change outfit", "change ring", "change ring-used" }), "the rows the partial restore put back");

            // The itemsocket table is not the snapshot's: --sockets refuses, without it the plan runs.
            SeedData(data, NewRows, socketSlots: 3);
            string socketLog = Path.Combine(dir, "socket.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, socketLog, true, false, output), Is.EqualTo(1), output.ToString());
            Assert.That(System.IO.File.Exists(socketLog), Is.False);
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, socketLog, false, false, output), Is.Zero, output.ToString());
            TestContext.Out.WriteLine(output.ToString());
            TestContext.Out.WriteLine($"checksum before {before}, after write {after}");
        } finally {
            foreach ((string name, string? value) in saved) {
                Environment.SetEnvironmentVariable(name, value);
            }
            try {
                using var db = new MySqlConnection(server);
                db.Open();
                new MySqlCommand($"DROP DATABASE IF EXISTS {OldDatabase}", db).ExecuteNonQuery();
            } catch (MySqlException) {
                // The server is gone; nothing to drop.
            }
            Directory.Delete(dir, true);
        }
    }

    // The glamour forge counts the played client's extraction table gives items that had none: the copies holding 0
    // take the new count (item rows wherever they are kept: the bag, worn, the account's storage, a mail; and personal
    // shop copies whose Item JSON has no GlamorForges member or 0), logged per item id in the dry run. A copy holding
    // more, and the copies of an item whose count went or stayed, are left. A second plan finds nothing; the write's
    // log puts both tables back byte for byte, and a copy changed after the write is not put back.
    [Test]
    public void GlamorForges_PlanWriteRestore() {
        string? server = Environment.GetEnvironmentVariable("MS2_TEST_ITEM_VALUES_DB");
        if (string.IsNullOrEmpty(server)) {
            Assert.Ignore("MS2_TEST_ITEM_VALUES_DB is not set to a scratch MySQL server");
        }
        const int gained = 11200072, lost = 11200056, kept = 11200001;
        string data = $"{server};Database={DataDatabase};oldguids=true";
        string game = $"{server};Database={GameDatabase};oldguids=true";
        string dir = Path.Combine(Path.GetTempPath(), $"itemvalues-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var output = new StringWriter();
        try {
            ItemMetadata[] oldRows = [
                Metadata(gained, TransferType.Untradeable), Metadata(lost, TransferType.Untradeable, glamorForges: 1),
                Metadata(kept, TransferType.Untradeable, glamorForges: 1),
            ];
            ItemMetadata[] newRows = [
                Metadata(gained, TransferType.Untradeable, glamorForges: 1), Metadata(lost, TransferType.Untradeable),
                Metadata(kept, TransferType.Untradeable, glamorForges: 1),
            ];
            SeedData(data, oldRows);
            string snapshot = Path.Combine(dir, "snapshot.tsv");
            Assert.That(ItemValuesCommand.Snapshot(data, snapshot, output), Is.Zero, output.ToString());
            SeedData(data, newRows);

            Dictionary<int, ItemMetadata> old = oldRows.ToDictionary(row => row.Id);
            var uids = new Dictionary<string, long>();
            using (var context = new Ms2Context(new DbContextOptionsBuilder().UseMySql(game, ServerVersion.AutoDetect(game)).Options)) {
                context.Database.EnsureDeleted();
                context.Database.EnsureCreated();
                Maple2.Database.Model.Account account = new Account { Username = "glamor" }!;
                context.Add(account);
                context.SaveChanges();
                var character = new Character { AccountId = account.Id, Name = "glamor", Job = Job.Knight, Mastery = new Mastery() };
                character.ReturnMaps.Push(2000062);
                Maple2.Database.Model.Character model = character!;
                context.Add(model);
                context.SaveChanges();
                long owner = model.Id;
                Maple2.Database.Model.Mail mail = new Mail { ReceiverId = owner, Title = "glamor" }!;
                context.Add(mail);
                context.SaveChanges();
                Item Copy(int id, short glamorForges, ItemGroup group = ItemGroup.Default) =>
                    new Item(old[id], 1, 1) { GlamorForges = glamorForges, Group = group };
                void Add(string name, Item item, long? itemOwner = null) {
                    Maple2.Database.Model.Item row = item!;
                    row.OwnerId = itemOwner ?? owner;
                    context.Add(row);
                    context.SaveChanges();
                    uids[name] = row.Id;
                }
                void Shop(int shopItemId, Item item) {
                    context.Add(new Maple2.Database.Model.Shop.CharacterShopItemData {
                        ShopId = 1, ShopItemId = shopItemId, OwnerId = owner, StockPurchased = 1, Item = item!,
                    });
                    context.SaveChanges();
                }
                Add("gained", Copy(gained, 0));
                Add("gained-2", Copy(gained, 0));
                Add("gained-holding-2", Copy(gained, 2));
                Add("lost", Copy(lost, 1));
                Add("kept-used", Copy(kept, 0));
                // The other places an item row is kept: worn (the character's gear), the account's storage and a mail.
                Add("worn", Copy(gained, 0, ItemGroup.Gear));
                Add("storage", Copy(gained, 0), account.Id);
                Add("mail", Copy(gained, 0), mail.Id);
                Shop(1, Copy(gained, 0));
                Shop(2, Copy(gained, 0));
                Shop(3, Copy(gained, 3));
            }
            string Scalar(string sql) {
                using var db = new MySqlConnection(game);
                db.Open();
                object? value = new MySqlCommand(sql, db).ExecuteScalar();
                return value is null or DBNull ? "NULL" : value.ToString()!;
            }
            // The JSON a serializer leaves out for 0, and an explicit 0 member.
            Assert.That(Scalar($"SELECT JSON_EXTRACT(Item, '$.GlamorForges') FROM {ShopTable} WHERE ShopItemId = 1"), Is.EqualTo("NULL"));
            Scalar($"UPDATE {ShopTable} SET Item = JSON_SET(Item, '$.GlamorForges', 0) WHERE ShopItemId = 2");
            var names = uids.ToDictionary(entry => entry.Value, entry => entry.Key);
            string Name(JsonElement line) => HasShop(line) ? $"shop {line.GetProperty("shopItemId").GetInt32()}" : names[line.GetProperty("uid").GetInt64()];
            string[] Glamor(List<JsonElement> lines) => lines.Where(line => Kind(line) is "glamor-change" or "shop-glamor-change")
                .Select(line => $"{Name(line)} {(line.GetProperty("glamorForges").ValueKind == JsonValueKind.Null ? "-" : line.GetProperty("glamorForges").GetInt32())}"
                                + $" -> {line.GetProperty("newGlamorForges").GetInt32()}").Order().ToArray();
            string Counts() => Scalar("SELECT GROUP_CONCAT(GlamorForges ORDER BY Id) FROM item") + " / "
                               + Scalar($"SELECT GROUP_CONCAT(COALESCE(JSON_EXTRACT(Item, '$.GlamorForges'), '-') ORDER BY ShopItemId) FROM {ShopTable}");
            Assert.That(Counts(), Is.EqualTo("0,0,2,1,0,0,0,0 / -,0,3"));
            var before = Checksums(game);

            // Dry run: the gained item with its copies, nothing written.
            string dryLog = Path.Combine(dir, "dry.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, dryLog, false, false, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(before));
            List<JsonElement> dry = Lines(dryLog);
            string[] changed = ["gained 0 -> 1", "gained-2 0 -> 1", "mail 0 -> 1", "shop 1 - -> 1", "shop 2 0 -> 1", "storage 0 -> 1", "worn 0 -> 1"];
            Assert.That(Glamor(dry), Is.EqualTo(changed));
            JsonElement id = dry.Single(line => Kind(line) == "glamor-id");
            Assert.That((id.GetProperty("itemId").GetInt32(), id.GetProperty("glamorForges").GetInt32(), id.GetProperty("newGlamorForges").GetInt32(),
                id.GetProperty("copies").GetInt32(), id.GetProperty("shopCopies").GetInt32()), Is.EqualTo((gained, 0, 1, 7, 2)));
            Assert.That(dry.First().GetProperty("glamorIds").GetInt32(), Is.EqualTo(1));
            JsonElement summary = dry.Single(line => Kind(line) == "summary");
            Assert.That((summary.GetProperty("changes").GetInt32(), summary.GetProperty("glamor").GetInt32(), summary.GetProperty("shopGlamor").GetInt32()),
                Is.EqualTo((0, 7, 2)));
            Assert.That(output.ToString(), Does.Contain($"item-values: glamour forges of {gained}: 0 -> 1, 7 copies (2 shop entries)"));

            // Write: the seven copies, committed; a second plan finds none.
            string writeLog = Path.Combine(dir, "write.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, writeLog, false, true, output), Is.Zero, output.ToString());
            List<JsonElement> written = Lines(writeLog);
            Assert.That(Glamor(written), Is.EqualTo(changed));
            JsonElement result = written.Single(line => Kind(line) == "result");
            Assert.That((result.GetProperty("committed").GetBoolean(), result.GetProperty("updated").GetInt32()), Is.EqualTo((true, 7)));
            Assert.That(Counts(), Is.EqualTo("1,1,2,1,0,1,1,1 / 1,1,3"));
            var after = Checksums(game);
            string againLog = Path.Combine(dir, "again.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, againLog, false, false, output), Is.Zero, output.ToString());
            Assert.That(Glamor(Lines(againLog)), Is.Empty);

            // Restore: a dry run writes nothing; the write puts every row back byte for byte (the shop copy's member is
            // removed again).
            var restoreDry = new StringWriter();
            Assert.That(ItemValuesCommand.Restore(game, writeLog, false, restoreDry), Is.Zero, restoreDry.ToString());
            Assert.That(restoreDry.ToString(), Does.Contain("7 logged glamour forge counts (2 shop entries), 7 to restore, 0 changed since or gone"));
            Assert.That(Checksums(game), Is.EqualTo(after));
            Assert.That(ItemValuesCommand.Restore(game, writeLog, true, output), Is.Zero, output.ToString());
            Assert.That(Checksums(game), Is.EqualTo(before));
            Assert.That(Counts(), Is.EqualTo("0,0,2,1,0,0,0,0 / -,0,3"));

            // A copy extracted from after the write (1 -> 0) and a shop copy changed after it are not put back.
            string secondLog = Path.Combine(dir, "second.jsonl");
            Assert.That(ItemValuesCommand.Plan(data, game, snapshot, secondLog, false, true, output), Is.Zero, output.ToString());
            Scalar($"UPDATE item SET GlamorForges = 0 WHERE Id = {uids["gained"]}");
            Scalar($"UPDATE {ShopTable} SET Item = JSON_SET(Item, '$.GlamorForges', 0) WHERE ShopItemId = 1");
            var partial = new StringWriter();
            Assert.That(ItemValuesCommand.Restore(game, secondLog, true, partial), Is.Zero, partial.ToString());
            Assert.That(partial.ToString(), Does.Contain("7 logged glamour forge counts (2 shop entries), 5 restored, 2 changed since or gone"));
            Assert.That(Counts(), Is.EqualTo("0,0,2,1,0,0,0,0 / 0,0,3"));
            TestContext.Out.WriteLine(output.ToString());
        } finally {
            Directory.Delete(dir, true);
        }
    }
}
