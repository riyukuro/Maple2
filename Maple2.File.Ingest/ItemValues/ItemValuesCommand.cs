using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Maple2.File.Ingest.ItemValues;

// The operator's one-off migration of saved items for the played-client item values (FORK.md, item values; run as
// `Maple2.File.Ingest item-values ...`, servers stopped):
//   item-values snapshot [--data-db <name>] [--socket-db <name>] <file>
//                                                 before the re-ingest: the item rows of the data database, as they are
//   item-values plan --snapshot <file> --log <file> [--sockets] [--same-data] [--write] [--data-db <name>] [--game-db <name>]
//                                                 after it: the copies to change, logged; with --write also changed,
//                                                 in one transaction. Besides the transfer and socket values: the
//                                                 copies holding 0 glamour forges of an item that had no count before
//                                                 and has one now take it (ItemValuesPlan.GlamorChanges)
//   item-values restore --log <file> [--write] [--game-db <name>]
//                                                 puts back the columns a written log changed
// Without --write nothing is written to a database. A snapshot or log is never overwritten. --data-db and --game-db
// name the database instead of DATA_DB_NAME and GAME_DB_NAME, which the ingest's .env sets over the environment.
public static class ItemValuesCommand {
    public const string Name = "item-values";
    private const string SnapshotHeader = "# item-values snapshot 2";
    private const string SnapshotPrefix = "# item-values snapshot ";
    private const string ShopTable = "character-shop-item-data";

    public static int Run(string[] args, TextWriter output) {
        try {
            string[] rest = args.Length > 0 ? args[1..] : [];
            return args.FirstOrDefault() switch {
                "snapshot" => Snapshot(rest, output),
                "plan" => Plan(rest, output),
                "restore" => Restore(rest, output),
                _ => Usage(output),
            };
        } catch (Exception ex) when (ex is ArgumentException or IOException or MySqlException or InvalidDataException) {
            output.WriteLine($"item-values: {ex.Message}");
            return 1;
        }
    }

    private static int Usage(TextWriter output) {
        output.WriteLine("usage: item-values snapshot [--data-db <name>] [--socket-db <name>] <file>");
        output.WriteLine("       item-values plan --snapshot <file> --log <file> [--sockets] [--same-data] [--write] [--data-db <name>] [--game-db <name>]");
        output.WriteLine("       item-values restore --log <file> [--write] [--game-db <name>] [--other-game-db]");
        return 2;
    }

    private static int Snapshot(string[] args, TextWriter output) {
        Dictionary<string, string?>? options = Options(args, ["--data-db", "--socket-db"], [], out List<string> files);
        if (options == null || files.Count != 1) {
            return Usage(output);
        }
        string data = ConnectionFor("DATA_DB_NAME", options.GetValueOrDefault("--data-db"));
        string? socketDatabase = options.GetValueOrDefault("--socket-db");
        return Snapshot(data, files[0], output, socketDatabase == null ? null : WithDatabase(data, socketDatabase));
    }

    // The item rows of the data database: id, property block, limit block, as stored. The header holds the row count,
    // the MD5 of the body (the lines after the header, each ending in \n) and the MD5 of the itemsocket table the old
    // socket shapes are read from (of socketConnection when given: a dump of the item table alone has none).
    public static int Snapshot(string dataConnection, string path, TextWriter output, string? socketConnection = null) {
        output.WriteLine($"item-values: data db {Describe(dataConnection)}"
                         + (socketConnection == null ? string.Empty : $", itemsocket table from {Describe(socketConnection)}"));
        if (System.IO.File.Exists(path)) {
            throw new IOException($"{path} exists; a snapshot is never overwritten");
        }
        Dictionary<int, (string Property, string Limit)> rows = ReadDataRows(dataConnection);
        string socketMd5 = SocketTableMd5(socketConnection ?? dataConnection)
                           ?? throw new InvalidDataException($"{Database(socketConnection ?? dataConnection)} has no {TableNames.ITEM_SOCKET} table "
                                                             + "(a dump of the item table alone?); name a data db that has it with --socket-db");
        var body = new StringBuilder();
        foreach ((int id, (string property, string limit)) in rows.OrderBy(entry => entry.Key)) {
            body.Append(id.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(property).Append('\t').Append(limit).Append('\n');
        }
        string bodyMd5 = Md5(body.ToString());
        using (var stream = new FileStream(path, FileMode.CreateNew)) {
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)) {
                writer.Write($"{SnapshotHeader}\t{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}\t{rows.Count}\t{bodyMd5}\t{socketMd5}\n");
                writer.Write(body);
            }
            stream.Flush(true);
        }
        output.WriteLine($"item-values: {rows.Count} item rows written to {path} (body md5 {bodyMd5}, itemsocket md5 {socketMd5})");
        return 0;
    }

    private static int Plan(string[] args, TextWriter output) {
        Dictionary<string, string?>? options = Options(args, ["--snapshot", "--log", "--data-db", "--game-db"],
            ["--sockets", "--write", "--same-data"], out List<string> rest);
        string? snapshot = options?.GetValueOrDefault("--snapshot");
        string? log = options?.GetValueOrDefault("--log");
        if (options == null || rest.Count != 0 || snapshot == null || log == null) {
            return Usage(output);
        }
        return Plan(ConnectionFor("DATA_DB_NAME", options.GetValueOrDefault("--data-db")), ConnectionFor("GAME_DB_NAME", options.GetValueOrDefault("--game-db")),
            snapshot, log, options.ContainsKey("--sockets"), options.ContainsKey("--write"), output, options.ContainsKey("--same-data"));
    }

    // sameData: run although no snapshot row differs from the current data (a locale whose rows the change left as they
    // were; the bind-on-equip and bind-on-trade rule is code and still applies). Otherwise such a snapshot is refused:
    // it was taken from the re-ingested data, and every data-driven change would be missed.
    public static int Plan(string dataConnection, string gameConnection, string snapshot, string log, bool sockets, bool write, TextWriter output,
            bool sameData = false) {
        output.WriteLine($"item-values: data db {Describe(dataConnection)}, game db {Describe(gameConnection)}");
        if (System.IO.File.Exists(log)) {
            throw new IOException($"{log} exists; a log is never overwritten");
        }
        SnapshotFile file = ReadSnapshotFile(snapshot);
        Dictionary<int, (string Property, string Limit)> current = ReadDataRows(dataConnection);
        int differ = file.Rows.Keys.Union(current.Keys)
            .Count(id => !file.Rows.TryGetValue(id, out (string, string) before) || !current.TryGetValue(id, out (string, string) after) || before != after);
        output.WriteLine($"item-values: {differ} item rows differ between the snapshot ({file.Rows.Count} rows) and the data db ({current.Count} rows)");
        if (differ == 0 && !sameData) {
            output.WriteLine("item-values: the snapshot is the current data, not the data from before the re-ingest; refused "
                             + "(--same-data runs it anyway, for a locale whose rows did not change)");
            return 1;
        }
        string? socketMd5 = SocketTableMd5(dataConnection);
        if (socketMd5 != file.SocketMd5) {
            if (sockets) {
                output.WriteLine($"item-values: the data db's {TableNames.ITEM_SOCKET} table (md5 {socketMd5 ?? "none"}) is not the snapshot's ({file.SocketMd5}); "
                                 + "--sockets reads the old socket shapes from it; refused");
                return 1;
            }
            output.WriteLine($"item-values: the data db's {TableNames.ITEM_SOCKET} table is not the snapshot's; not read without --sockets");
        }
        Dictionary<int, ItemValueRow> old = file.Rows.ToDictionary(entry => entry.Key, entry => Row(entry.Key, entry.Value.Property, entry.Value.Limit));
        Dictionary<int, ItemValueRow> now = current.ToDictionary(entry => entry.Key, entry => Row(entry.Key, entry.Value.Property, entry.Value.Limit));
        ItemSocketTable table = ReadSocketTable(dataConnection);

        using var connection = new MySqlConnection(gameConnection);
        connection.Open();
        using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        string serverUuid = ServerUuid(connection, transaction);
        Dictionary<long, Job> jobs = ReadJobs(connection, transaction);
        Dictionary<long, string> modified = new();
        List<StoredItem> items = ReadItems(connection, transaction, write, modified);
        List<StoredItem> shopItems = ReadShopItems(connection, transaction, write);
        ItemValuesPlan.Result plan = ItemValuesPlan.Build(old, now, table, items.Concat(shopItems), jobs, sockets);
        Dictionary<int, int> gained = ItemValuesPlan.GainedGlamorForges(old, now);
        List<GlamorChange> glamor = ItemValuesPlan.GlamorChanges(old, now, items.Concat(shopItems));
        int shopGlamor = glamor.Count(change => change.Item.Shop != null);
        Dictionary<int, (int Copies, int Shop)> glamorById = glamor.GroupBy(change => change.Item.ItemId)
            .ToDictionary(group => group.Key, group => (group.Count(), group.Count(change => change.Item.Shop != null)));
        int shopChanges = plan.Changes.Count(change => change.Item.Shop != null);
        int transferChanges = plan.Changes.Count(change => change.TransferChanged);
        int socketChanges = plan.Changes.Count(change => change.SocketChanged);
        int socketTransferChanges = plan.Changes.Count(change => change.SocketTransferChanged);

        // The log is complete on disk before any row is written.
        using (var stream = new FileStream(log, FileMode.CreateNew)) {
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)) {
                WriteLine(writer, json => {
                    json.WriteString("kind", "header");
                    json.WriteString("mode", write ? "write" : "dry-run");
                    json.WriteBoolean("sockets", sockets);
                    json.WriteString("snapshot", Path.GetFileName(snapshot));
                    json.WriteString("snapshotMd5", file.BodyMd5);
                    json.WriteString("dataDb", Database(dataConnection));
                    json.WriteString("gameDb", Database(gameConnection));
                    json.WriteString("serverUuid", serverUuid);
                    json.WriteNumber("rowsDiffer", differ);
                    json.WriteNumber("glamorIds", gained.Count);
                    json.WriteString("utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
                });
                foreach (ItemChange change in plan.Changes) {
                    WriteLine(writer, json => {
                        json.WriteString("kind", change.Item.Shop == null ? "change" : "shop-change");
                        Identify(json, change.Item);
                        json.WriteNumber("flag", (int) change.Flag);
                        json.WriteNumber("trades", change.Trades);
                        json.WriteNumber("newFlag", (int) change.NewFlag);
                        json.WriteNumber("newTrades", change.NewTrades);
                        json.WriteBoolean("transferChanged", change.TransferChanged);
                        json.WriteBoolean("socketChanged", change.SocketChanged);
                        json.WriteBoolean("socketTransferChanged", change.SocketTransferChanged);
                        json.WriteString("transfer", change.Item.Transfer);
                        json.WriteString("newTransfer", change.NewTransfer);
                        json.WriteString("socket", change.Item.Socket);
                        json.WriteString("newSocket", change.NewSocket);
                        if (change.Item.Shop == null) {
                            json.WriteString("lastModified", modified.GetValueOrDefault(change.Item.Uid));
                        }
                    });
                }
                // Every item that gained a glamour forge count, with the copies of it that take the count.
                foreach ((int itemId, int count) in gained.OrderBy(entry => entry.Key)) {
                    (int copies, int shop) = glamorById.GetValueOrDefault(itemId);
                    WriteLine(writer, json => {
                        json.WriteString("kind", "glamor-id");
                        json.WriteNumber("itemId", itemId);
                        json.WriteNumber("glamorForges", 0);
                        json.WriteNumber("newGlamorForges", count);
                        json.WriteNumber("copies", copies);
                        json.WriteNumber("shopCopies", shop);
                    });
                }
                foreach (GlamorChange change in glamor) {
                    WriteLine(writer, json => {
                        json.WriteString("kind", change.Item.Shop == null ? "glamor-change" : "shop-glamor-change");
                        Identify(json, change.Item);
                        // null: the shop copy's JSON has no GlamorForges member (0); restore removes it again.
                        if (change.Item.GlamorForges is int stored) {
                            json.WriteNumber("glamorForges", stored);
                        } else {
                            json.WriteNull("glamorForges");
                        }
                        json.WriteNumber("newGlamorForges", change.NewCount);
                    });
                }
                foreach ((string kind, ItemLeft left) in plan.Left.Select(left => ("leave", left)).Concat(plan.Logged.Select(logged => ("logged", logged)))) {
                    WriteLine(writer, json => {
                        json.WriteString("kind", kind);
                        json.WriteString("reason", left.Reason);
                        Identify(json, left.Item);
                        json.WriteString("detail", left.Detail);
                        json.WriteString("transfer", left.Item.Transfer);
                        json.WriteString("socket", left.Item.Socket);
                    });
                }
                WriteLine(writer, json => {
                    json.WriteString("kind", "summary");
                    json.WriteNumber("checked", plan.Checked);
                    json.WriteNumber("items", items.Count);
                    json.WriteNumber("shopItems", shopItems.Count);
                    json.WriteNumber("changes", plan.Changes.Count);
                    json.WriteNumber("shopChanges", shopChanges);
                    json.WriteNumber("transfer", transferChanges);
                    json.WriteNumber("sockets", socketChanges);
                    json.WriteNumber("socketTransfer", socketTransferChanges);
                    json.WriteNumber("glamor", glamor.Count);
                    json.WriteNumber("shopGlamor", shopGlamor);
                    foreach (IGrouping<string, ItemLeft> group in plan.Left.GroupBy(left => left.Reason).OrderBy(group => group.Key)) {
                        json.WriteNumber($"leave:{group.Key}", group.Count());
                    }
                    foreach (IGrouping<string, ItemLeft> group in plan.Logged.GroupBy(logged => logged.Reason).OrderBy(group => group.Key)) {
                        json.WriteNumber($"logged:{group.Key}", group.Count());
                    }
                });
            }
            stream.Flush(true);
        }

        output.WriteLine($"item-values: {plan.Checked} copies checked ({items.Count} items, {shopItems.Count} shop entries), {plan.Changes.Count} to change "
                         + $"({shopChanges} of them shop entries): {transferChanges} flag and trades, {socketChanges} sockets "
                         + $"({socketTransferChanges} of these also the no-socket-transfer bit)");
        output.WriteLine($"item-values: {plan.Left.Count} left: {Groups(plan.Left)}");
        output.WriteLine($"item-values: logged only (not left; such a copy is changed when the rule above says so): {Groups(plan.Logged)}");
        output.WriteLine($"item-values: {gained.Count} items gained a glamour forge count (0 before the re-ingest); {glamor.Count} copies "
                         + $"holding 0 take it ({shopGlamor} of them shop entries)");
        foreach ((int itemId, (int copies, int shop)) in glamorById.OrderBy(entry => entry.Key)) {
            output.WriteLine($"item-values: glamour forges of {itemId}: 0 -> {gained[itemId]}, {copies} copies ({shop} shop entries)");
        }
        output.WriteLine($"item-values: log {log}");
        if (!write) {
            output.WriteLine("item-values: dry run, nothing written (--write writes)");
            return 0;
        }

        int updated = 0;
        try {
            foreach (ItemChange change in plan.Changes) {
                StoredItem item = change.Item;
                updated += item.Shop == null
                    ? Update(connection, transaction, item.Uid, item.OwnerId, item.Transfer, item.Socket, change.NewTransfer, change.NewSocket)
                    : UpdateShop(connection, transaction, item.Shop, item.OwnerId, item.Transfer, item.Socket, change.NewTransfer, change.NewSocket);
            }
            foreach (GlamorChange change in glamor) {
                updated += Glamor(connection, transaction, change.Item.Shop, change.Item.Uid, change.Item.OwnerId, change.Item.GlamorForges,
                    change.NewCount, true);
            }
            if (updated != plan.Changes.Count + glamor.Count) {
                transaction.Rollback();
                AppendResult(log, false, updated, "rows changed since they were read");
                output.WriteLine($"item-values: {updated} of {plan.Changes.Count + glamor.Count} rows matched; rolled back, nothing written");
                return 1;
            }
            transaction.Commit();
        } catch (Exception ex) {
            // Nothing is committed (or, if the commit itself failed, not known to be): the log says so, and restore
            // takes only a log with a committed result. A new plan shows what the database holds.
            TryRollback(transaction);
            AppendResult(log, false, updated, ex.Message);
            throw;
        }
        AppendResult(log, true, updated);
        output.WriteLine($"item-values: {updated} rows written ({shopChanges} of them shop entries; {glamor.Count} glamour forge counts, "
                         + $"{shopGlamor} of them shop entries), committed");
        return 0;
    }

    private static int Restore(string[] args, TextWriter output) {
        Dictionary<string, string?>? options = Options(args, ["--log", "--game-db"], ["--write", "--other-game-db"], out List<string> rest);
        string? log = options?.GetValueOrDefault("--log");
        if (options == null || rest.Count != 0 || log == null) {
            return Usage(output);
        }
        return Restore(ConnectionFor("GAME_DB_NAME", options.GetValueOrDefault("--game-db")), log, options.ContainsKey("--write"), output,
            options.ContainsKey("--other-game-db"));
    }

    // Puts back the transfer and socket values of every logged change (item rows and shop entries), and the glamour
    // forge count of every logged glamour change (0, or no member in a shop copy), whose row still holds what the
    // migration wrote; a row changed since is left and counted. Only the log of a committed write is
    // taken: a dry run's log, a rolled-back write's, or a write's without a result line wrote nothing to put back.
    // Item ids and owner ids repeat across servers, so a log is put back only on the game db it was written on (same
    // name and same mysql server uuid); otherGameDb overrides that, for a database moved to another server.
    public static int Restore(string gameConnection, string log, bool write, TextWriter output, bool otherGameDb = false) {
        output.WriteLine($"item-values: game db {Describe(gameConnection)}");
        var changes = new List<(ShopEntry? Shop, long Owner, long Uid, string? Transfer, string? Socket, string? NewTransfer, string? NewSocket)>();
        var glamor = new List<(ShopEntry? Shop, long Owner, long Uid, int? GlamorForges, int NewGlamorForges)>();
        string? mode = null;
        string? logGame = null;
        string? logServer = null;
        bool? committed = null;
        foreach (string line in System.IO.File.ReadLines(log)) {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            string? kind = root.GetProperty("kind").GetString();
            switch (kind) {
                case "header":
                    mode = Text(root, "mode");
                    logGame = Text(root, "gameDb");
                    logServer = Text(root, "serverUuid");
                    break;
                case "result":
                    committed = root.GetProperty("committed").GetBoolean() && committed != false;
                    break;
                case "change":
                case "shop-change":
                    ShopEntry? shop = kind == "change" ? null
                        : new ShopEntry(root.GetProperty("shopId").GetInt32(), root.GetProperty("shopItemId").GetInt32());
                    changes.Add((shop, root.GetProperty("owner").GetInt64(), root.GetProperty("uid").GetInt64(), Text(root, "transfer"), Text(root, "socket"),
                        Text(root, "newTransfer"), Text(root, "newSocket")));
                    break;
                case "glamor-change":
                case "shop-glamor-change":
                    ShopEntry? glamorShop = kind == "glamor-change" ? null
                        : new ShopEntry(root.GetProperty("shopId").GetInt32(), root.GetProperty("shopItemId").GetInt32());
                    JsonElement stored = root.GetProperty("glamorForges");
                    glamor.Add((glamorShop, root.GetProperty("owner").GetInt64(), root.GetProperty("uid").GetInt64(),
                        stored.ValueKind == JsonValueKind.Null ? null : stored.GetInt32(), root.GetProperty("newGlamorForges").GetInt32()));
                    break;
            }
        }

        if (mode != "write" || committed != true) {
            string why = mode != "write" ? mode ?? "no header" : committed == null ? "no result line" : "not committed";
            output.WriteLine($"item-values: {log} is not the log of a committed write ({why}); nothing to restore");
            return 1;
        }

        using var connection = new MySqlConnection(gameConnection);
        connection.Open();
        using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        string server = ServerUuid(connection, transaction);
        if (logGame != Database(gameConnection) || logServer != server) {
            string where = $"game db {logGame ?? "(none)"} on mysql server {logServer ?? "(none)"}; this is {Database(gameConnection)} on {server}";
            if (!otherGameDb) {
                output.WriteLine($"item-values: the log was written on {where}; refused (--other-game-db restores it here anyway)");
                return 1;
            }
            output.WriteLine($"item-values: the log was written on {where}; --other-game-db given");
        }
        int restored = 0, differ = 0;
        foreach ((ShopEntry? shop, long owner, long uid, string? transfer, string? socket, string? newTransfer, string? newSocket) in changes) {
            int rows = (write, shop) switch {
                (true, null) => Update(connection, transaction, uid, owner, newTransfer, newSocket, transfer, socket),
                (true, _) => UpdateShop(connection, transaction, shop, owner, newTransfer, newSocket, transfer, socket),
                (false, null) => Matches(connection, transaction, uid, owner, newTransfer, newSocket),
                (false, _) => MatchesShop(connection, transaction, shop, owner, newTransfer, newSocket),
            };
            if (rows == 1) {
                restored++;
            } else {
                differ++;
            }
        }
        int glamorRestored = 0, glamorDiffer = 0;
        foreach ((ShopEntry? shop, long owner, long uid, int? glamorForges, int newGlamorForges) in glamor) {
            if (Glamor(connection, transaction, shop, uid, owner, newGlamorForges, glamorForges, write) == 1) {
                glamorRestored++;
            } else {
                glamorDiffer++;
            }
        }
        if (write) {
            transaction.Commit();
        } else {
            transaction.Rollback();
        }
        output.WriteLine($"item-values: {changes.Count} logged changes ({changes.Count(change => change.Shop != null)} shop entries), "
                         + $"{restored} {(write ? "restored" : "to restore")}, {differ} changed since or gone (left)");
        output.WriteLine($"item-values: {glamor.Count} logged glamour forge counts ({glamor.Count(change => change.Shop != null)} shop entries), "
                         + $"{glamorRestored} {(write ? "restored" : "to restore")}, {glamorDiffer} changed since or gone (left)");
        if (!write) {
            output.WriteLine("item-values: dry run, nothing written (--write writes)");
        }
        return 0;
    }

    // Sets the two columns where the row still holds the expected ones (JSON compared as values).
    private static int Update(MySqlConnection connection, MySqlTransaction transaction, long uid, long owner, string? transfer, string? socket,
            string? newTransfer, string? newSocket) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE `item` SET `Transfer` = @newTransfer, `Socket` = @newSocket "
                              + $"WHERE {ItemMatch}";
        command.Parameters.AddWithValue("@uid", uid);
        command.Parameters.AddWithValue("@owner", owner);
        AddValues(command, transfer, socket, newTransfer, newSocket);
        return command.ExecuteNonQuery();
    }

    private static int Matches(MySqlConnection connection, MySqlTransaction transaction, long uid, long owner, string? transfer, string? socket) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM `item` "
                              + $"WHERE {ItemMatch}";
        command.Parameters.AddWithValue("@uid", uid);
        command.Parameters.AddWithValue("@owner", owner);
        AddValues(command, transfer, socket, null, null);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    // The same for the copy in a personal shop entry's Item column: its Transfer and Socket members, where the entry
    // still holds the expected ones. A null value is a member the copy does not have (it is removed).
    private static int UpdateShop(MySqlConnection connection, MySqlTransaction transaction, ShopEntry shop, long owner, string? transfer, string? socket,
            string? newTransfer, string? newSocket) {
        string value = "`Item`";
        value = newTransfer == null ? $"JSON_REMOVE({value}, '$.Transfer')" : $"JSON_SET({value}, '$.Transfer', CAST(@newTransfer AS JSON))";
        value = newSocket == null ? $"JSON_REMOVE({value}, '$.Socket')" : $"JSON_SET({value}, '$.Socket', CAST(@newSocket AS JSON))";
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"UPDATE `{ShopTable}` SET `Item` = {value} WHERE {ShopMatch}";
        AddShop(command, shop, owner);
        AddValues(command, transfer, socket, newTransfer, newSocket);
        return command.ExecuteNonQuery();
    }

    private static int MatchesShop(MySqlConnection connection, MySqlTransaction transaction, ShopEntry shop, long owner, string? transfer, string? socket) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"SELECT COUNT(*) FROM `{ShopTable}` WHERE {ShopMatch}";
        AddShop(command, shop, owner);
        AddValues(command, transfer, socket, null, null);
        return Convert.ToInt32(command.ExecuteScalar());
    }

    // Sets a copy's glamour forge count to value where it still holds expected (with write; else counts the rows that
    // hold it): the item row's GlamorForges column, or the GlamorForges member of a personal shop entry's Item JSON.
    // A null value is a member the shop copy does not have (it is removed); a null expected matches a copy without one.
    private static int Glamor(MySqlConnection connection, MySqlTransaction transaction, ShopEntry? shop, long uid, long owner, int? expected, int? value,
            bool write) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        if (shop == null) {
            if (expected == null || value == null) {
                throw new InvalidDataException($"item {uid}: an item row's glamour forge count is never empty");
            }
            command.CommandText = write
                ? "UPDATE `item` SET `GlamorForges` = @value WHERE `Id` = @uid AND `OwnerId` = @owner AND `GlamorForges` = @expected"
                : "SELECT COUNT(*) FROM `item` WHERE `Id` = @uid AND `OwnerId` = @owner AND `GlamorForges` = @expected";
            command.Parameters.AddWithValue("@uid", uid);
            command.Parameters.AddWithValue("@owner", owner);
        } else {
            const string member = "JSON_EXTRACT(`Item`, '$.GlamorForges')";
            string match = $"`ShopId` = @shopId AND `ShopItemId` = @shopItemId AND `OwnerId` = @owner AND "
                           + (expected == null ? $"{member} IS NULL" : $"JSON_TYPE({member}) = 'INTEGER' AND CAST({member} AS SIGNED) = @expected");
            string set = value == null ? "JSON_REMOVE(`Item`, '$.GlamorForges')" : "JSON_SET(`Item`, '$.GlamorForges', @value)";
            command.CommandText = write
                ? $"UPDATE `{ShopTable}` SET `Item` = {set} WHERE {match}"
                : $"SELECT COUNT(*) FROM `{ShopTable}` WHERE {match}";
            AddShop(command, shop, owner);
        }
        command.Parameters.AddWithValue("@expected", (object?) expected ?? DBNull.Value);
        command.Parameters.AddWithValue("@value", (object?) value ?? DBNull.Value);
        return write ? command.ExecuteNonQuery() : Convert.ToInt32(command.ExecuteScalar());
    }

    private const string ItemMatch = "`Id` = @uid AND `OwnerId` = @owner "
                                     + "AND `Transfer` <=> CAST(@transfer AS JSON) AND `Socket` <=> CAST(@socket AS JSON)";

    private const string ShopMatch = "`ShopId` = @shopId AND `ShopItemId` = @shopItemId AND `OwnerId` = @owner "
                                     + "AND JSON_EXTRACT(`Item`, '$.Transfer') <=> CAST(@transfer AS JSON) AND JSON_EXTRACT(`Item`, '$.Socket') <=> CAST(@socket AS JSON)";

    private static void AddShop(MySqlCommand command, ShopEntry shop, long owner) {
        command.Parameters.AddWithValue("@shopId", shop.ShopId);
        command.Parameters.AddWithValue("@shopItemId", shop.ShopItemId);
        command.Parameters.AddWithValue("@owner", owner);
    }

    private static void AddValues(MySqlCommand command, string? transfer, string? socket, string? newTransfer, string? newSocket) {
        command.Parameters.AddWithValue("@transfer", (object?) transfer ?? DBNull.Value);
        command.Parameters.AddWithValue("@socket", (object?) socket ?? DBNull.Value);
        command.Parameters.AddWithValue("@newTransfer", (object?) newTransfer ?? DBNull.Value);
        command.Parameters.AddWithValue("@newSocket", (object?) newSocket ?? DBNull.Value);
    }

    private static Dictionary<int, (string Property, string Limit)> ReadDataRows(string dataConnection) {
        var rows = new Dictionary<int, (string, string)>();
        using var connection = new MySqlConnection(dataConnection);
        connection.Open();
        using MySqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT `Id`, `Property`, `Limit` FROM `item`";
        using MySqlDataReader reader = command.ExecuteReader();
        while (reader.Read()) {
            rows[reader.GetInt32(0)] = (reader.GetString(1), reader.GetString(2));
        }
        return rows;
    }

    // The MD5 of the itemsocket row of the data database's table table as stored; null when there is none.
    private static string? SocketTableMd5(string dataConnection) {
        using var connection = new MySqlConnection(dataConnection);
        connection.Open();
        using MySqlCommand command = connection.CreateCommand();
        command.CommandText = "SELECT `Table` FROM `table` WHERE `Name` = @name";
        command.Parameters.AddWithValue("@name", TableNames.ITEM_SOCKET);
        try {
            return command.ExecuteScalar() is string table ? Md5(table) : null;
        } catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.NoSuchTable) {
            return null;
        }
    }

    private sealed record SnapshotFile(Dictionary<int, (string Property, string Limit)> Rows, string BodyMd5, string SocketMd5);

    public static Dictionary<int, ItemValueRow> ReadSnapshot(string path) =>
        ReadSnapshotFile(path).Rows.ToDictionary(entry => entry.Key, entry => Row(entry.Key, entry.Value.Property, entry.Value.Limit));

    private static SnapshotFile ReadSnapshotFile(string path) {
        var rows = new Dictionary<int, (string, string)>();
        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        string[]? header = null;
        foreach (string line in System.IO.File.ReadLines(path)) {
            string[] fields = line.Split('\t');
            if (header == null) {
                if (fields[0] != SnapshotHeader || fields.Length != 5) {
                    throw new InvalidDataException(fields[0].StartsWith(SnapshotPrefix, StringComparison.Ordinal)
                        ? $"{path} was made by an earlier item-values (no body or itemsocket md5); make it again"
                        : $"{path} is not an item-values snapshot");
                }
                header = fields;
                continue;
            }
            md5.AppendData(Encoding.UTF8.GetBytes(line + "\n"));
            if (fields.Length != 3) {
                throw new InvalidDataException($"{path}: bad row {line[..Math.Min(line.Length, 40)]}");
            }
            rows[int.Parse(fields[0], CultureInfo.InvariantCulture)] = (fields[1], fields[2]);
        }
        if (header == null) {
            throw new InvalidDataException($"{path} is not an item-values snapshot");
        }
        int expected = int.Parse(header[2], CultureInfo.InvariantCulture);
        if (rows.Count != expected) {
            throw new InvalidDataException($"{path} holds {rows.Count} rows of {expected}");
        }
        string bodyMd5 = Convert.ToHexString(md5.GetHashAndReset()).ToLowerInvariant();
        if (bodyMd5 != header[3]) {
            throw new InvalidDataException($"{path}: the body md5 is {bodyMd5}, the header says {header[3]}");
        }
        return new SnapshotFile(rows, bodyMd5, header[4]);
    }

    private static ItemValueRow Row(int id, string property, string limit) {
        ItemMetadataProperty? propertyRow = JsonSerializer.Deserialize<ItemMetadataProperty>(property, PropertyBuilderExtensions.Options);
        ItemMetadataLimit? limitRow = JsonSerializer.Deserialize<ItemMetadataLimit>(limit, PropertyBuilderExtensions.Options);
        if (propertyRow == null || limitRow == null) {
            throw new InvalidDataException($"item {id}: no property or limit block");
        }
        return new ItemValueRow(propertyRow, limitRow);
    }

    private static ItemSocketTable ReadSocketTable(string dataConnection) {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseMySql(dataConnection, ServerVersion.AutoDetect(dataConnection)).Options;
        using var context = new MetadataContext(options);
        return context.TableMetadata.AsNoTracking().FirstOrDefault(table => table.Name == TableNames.ITEM_SOCKET)?.Table as ItemSocketTable
               ?? throw new InvalidDataException($"the data database has no {TableNames.ITEM_SOCKET} table");
    }

    private static string ServerUuid(MySqlConnection connection, MySqlTransaction transaction) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT @@server_uuid";
        return Convert.ToString(command.ExecuteScalar(), CultureInfo.InvariantCulture) ?? "";
    }

    private static Dictionary<long, Job> ReadJobs(MySqlConnection connection, MySqlTransaction transaction) {
        var jobs = new Dictionary<long, Job>();
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT `Id`, `Job` FROM `character`";
        using MySqlDataReader reader = command.ExecuteReader();
        while (reader.Read()) {
            jobs[reader.GetInt64(0)] = (Job) Int(reader, 1);
        }
        return jobs;
    }

    // Every saved item; with forUpdate the rows are locked for the transaction.
    private static List<StoredItem> ReadItems(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate,
            Dictionary<long, string> modified) {
        var items = new List<StoredItem>();
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT `Id`, `OwnerId`, `ItemId`, `Rarity`, `Group`, `Amount`, `Transfer`, `Socket`, `Binding`, "
                              + "DATE_FORMAT(`LastModified`, '%Y-%m-%d %H:%i:%s.%f'), `GlamorForges` FROM `item` ORDER BY `Id`"
                              + (forUpdate ? " FOR UPDATE" : string.Empty);
        using MySqlDataReader reader = command.ExecuteReader();
        while (reader.Read()) {
            long uid = reader.GetInt64(0);
            items.Add(new StoredItem(uid, Int(reader, 2), reader.GetInt64(1), Int(reader, 3), (ItemGroup) Int(reader, 4),
                Int(reader, 5), Nullable(reader, 6), Nullable(reader, 7), Nullable(reader, 8), GlamorForges: Int(reader, 10)));
            modified[uid] = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);
        }
        return items;
    }

    // The item copies personal shop entries hold (character-shop-item-data, Item: a whole item as JSON; a purchase
    // clones it). A member the JSON leaves out is the default (0, or no transfer or socket block); GlamorForges is read
    // as null when left out (the copy holds 0) and as -1 when it is not a whole number (the copy is not one to change).
    private static List<StoredItem> ReadShopItems(MySqlConnection connection, MySqlTransaction transaction, bool forUpdate) {
        var items = new List<StoredItem>();
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        static string Number(string member) => $"CAST(COALESCE(JSON_EXTRACT(`Item`, '$.{member}'), 0) AS SIGNED)";
        command.CommandText = $"SELECT `ShopId`, `ShopItemId`, `OwnerId`, {Number("Id")}, {Number("ItemId")}, {Number("Rarity")}, {Number("Group")}, "
                              + $"{Number("Amount")}, JSON_EXTRACT(`Item`, '$.Transfer'), JSON_EXTRACT(`Item`, '$.Socket'), JSON_EXTRACT(`Item`, '$.Binding'), "
                              + "IF(JSON_TYPE(JSON_EXTRACT(`Item`, '$.GlamorForges')) = 'INTEGER', CAST(JSON_EXTRACT(`Item`, '$.GlamorForges') AS SIGNED), "
                              + "IF(JSON_EXTRACT(`Item`, '$.GlamorForges') IS NULL, NULL, -1)) "
                              + $"FROM `{ShopTable}` WHERE `Item` IS NOT NULL ORDER BY `OwnerId`, `ShopId`, `ShopItemId`"
                              + (forUpdate ? " FOR UPDATE" : string.Empty);
        using MySqlDataReader reader = command.ExecuteReader();
        while (reader.Read()) {
            items.Add(new StoredItem(Convert.ToInt64(reader.GetValue(3), CultureInfo.InvariantCulture), Int(reader, 4), reader.GetInt64(2), Int(reader, 5),
                (ItemGroup) Int(reader, 6), Int(reader, 7), Nullable(reader, 8), Nullable(reader, 9), Nullable(reader, 10),
                new ShopEntry(Int(reader, 0), Int(reader, 1)), reader.IsDBNull(11) ? null : Int(reader, 11)));
        }
        return items;
    }

    private static int Int(MySqlDataReader reader, int column) => Convert.ToInt32(reader.GetValue(column), CultureInfo.InvariantCulture);

    private static string? Nullable(MySqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static void Identify(Utf8JsonWriter json, StoredItem item) {
        if (item.Shop != null) {
            json.WriteNumber("shopId", item.Shop.ShopId);
            json.WriteNumber("shopItemId", item.Shop.ShopItemId);
        }
        json.WriteNumber("uid", item.Uid);
        json.WriteNumber("itemId", item.ItemId);
        json.WriteNumber("owner", item.OwnerId);
        json.WriteNumber("group", (int) item.Group);
        json.WriteNumber("rarity", item.Rarity);
        json.WriteNumber("amount", item.Amount);
    }

    private static string Groups(List<ItemLeft> entries) => entries.Count == 0 ? "none"
        : string.Join(", ", entries.GroupBy(entry => entry.Reason).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}"));

    private static void WriteLine(TextWriter writer, Action<Utf8JsonWriter> write) {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }
        writer.Write(Encoding.UTF8.GetString(buffer.ToArray()));
        writer.Write('\n');
    }

    // The result line, fsynced. The log's directory is not fsynced (FORK.md: keep a copy of the log elsewhere).
    private static void AppendResult(string log, bool committed, int updated, string? error = null) {
        using var stream = new FileStream(log, FileMode.Append);
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)) {
            WriteLine(writer, json => {
                json.WriteString("kind", "result");
                json.WriteBoolean("committed", committed);
                json.WriteNumber("updated", updated);
                if (error != null) {
                    json.WriteString("error", error);
                }
            });
        }
        stream.Flush(true);
    }

    private static void TryRollback(MySqlTransaction transaction) {
        try {
            transaction.Rollback();
        } catch (Exception ex) when (ex is MySqlException or InvalidOperationException) {
            // The connection is gone; the server rolls the transaction back.
        }
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Md5(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    // The options of a command: each valued name takes the next argument, each switch stands alone; the other
    // arguments are returned as positional. Null for an unknown option or a valued one without its value.
    private static Dictionary<string, string?>? Options(string[] args, string[] valued, string[] switches, out List<string> positional) {
        var options = new Dictionary<string, string?>();
        positional = [];
        for (int i = 0; i < args.Length; i++) {
            if (valued.Contains(args[i])) {
                if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) {
                    return null;
                }
                options[args[i]] = args[++i];
            } else if (switches.Contains(args[i])) {
                options[args[i]] = null;
            } else if (args[i].StartsWith("--", StringComparison.Ordinal)) {
                return null;
            } else {
                positional.Add(args[i]);
            }
        }
        return options;
    }

    // The connection the ingest and the servers build (Program.cs, GameDbModule) from DB_IP, DB_PORT, DB_USER,
    // DB_PASSWORD and the database name: database when given (--data-db, --game-db), else the variable. The ingest
    // loads .env over the environment first, so the variable is .env's when .env sets it.
    public static string ConnectionFor(string databaseVariable, string? database) {
        string? server = Environment.GetEnvironmentVariable("DB_IP");
        string? port = Environment.GetEnvironmentVariable("DB_PORT");
        database ??= Environment.GetEnvironmentVariable(databaseVariable);
        string? user = Environment.GetEnvironmentVariable("DB_USER");
        string? secret = Environment.GetEnvironmentVariable("DB_PASSWORD");
        if (server == null || port == null || database == null || user == null || secret == null) {
            throw new ArgumentException(DatabaseSettings.Problem(databaseVariable) ?? $"Database connection information was not set (DB_IP, DB_PORT, {databaseVariable}, DB_USER, DB_PASSWORD)");
        }
        var builder = new MySqlConnectionStringBuilder {
            Server = server, Port = uint.Parse(port, CultureInfo.InvariantCulture), Database = database, UserID = user, OldGuids = true,
        };
        builder[nameof(builder.Password)] = secret;
        return builder.ConnectionString;
    }

    private static string WithDatabase(string connection, string database) =>
        new MySqlConnectionStringBuilder(connection) { Database = database }.ConnectionString;

    private static string Database(string connection) => new MySqlConnectionStringBuilder(connection).Database;

    private static string Describe(string connection) {
        var builder = new MySqlConnectionStringBuilder(connection);
        return $"{builder.Database} @ {builder.Server}:{builder.Port}";
    }
}
