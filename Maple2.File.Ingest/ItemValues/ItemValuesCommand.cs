using System.Data;
using System.Globalization;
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
//   item-values snapshot <file>                   before the re-ingest: the item rows of the data database, as they are
//   item-values plan --snapshot <file> --log <file> [--sockets] [--write]
//                                                 after it: the copies to change, logged; with --write also changed,
//                                                 in one transaction
//   item-values restore --log <file> [--write]    puts back the columns a written log changed
// Without --write nothing is written to a database. A log is never overwritten.
public static class ItemValuesCommand {
    public const string Name = "item-values";
    private const string SnapshotHeader = "# item-values snapshot 1";

    public static int Run(string[] args, TextWriter output) {
        try {
            return args.FirstOrDefault() switch {
                "snapshot" when args.Length == 2 => Snapshot(DataConnection(), args[1], output),
                "plan" => Plan(args[1..], output),
                "restore" => Restore(args[1..], output),
                _ => Usage(output),
            };
        } catch (Exception ex) when (ex is ArgumentException or IOException or MySqlException or InvalidDataException) {
            output.WriteLine($"item-values: {ex.Message}");
            return 1;
        }
    }

    private static int Usage(TextWriter output) {
        output.WriteLine("usage: item-values snapshot <file>");
        output.WriteLine("       item-values plan --snapshot <file> --log <file> [--sockets] [--write]");
        output.WriteLine("       item-values restore --log <file> [--write]");
        return 2;
    }

    // The item rows of the data database (DATA_DB_NAME): id, property block, limit block, as stored.
    public static int Snapshot(string dataConnection, string path, TextWriter output) {
        if (System.IO.File.Exists(path)) {
            throw new IOException($"{path} exists; a snapshot is never overwritten");
        }
        Dictionary<int, (string Property, string Limit)> rows = ReadDataRows(dataConnection);
        using (var writer = new StreamWriter(new FileStream(path, FileMode.CreateNew), new UTF8Encoding(false))) {
            writer.WriteLine($"{SnapshotHeader}\t{DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture)}\t{rows.Count}");
            foreach ((int id, (string property, string limit)) in rows.OrderBy(entry => entry.Key)) {
                writer.WriteLine($"{id}\t{property}\t{limit}");
            }
        }
        output.WriteLine($"item-values: {rows.Count} item rows written to {path}");
        return 0;
    }

    private static int Plan(string[] args, TextWriter output) {
        string? snapshot = Option(args, "--snapshot");
        string? log = Option(args, "--log");
        if (snapshot == null || log == null) {
            return Usage(output);
        }
        bool write = args.Contains("--write");
        bool sockets = args.Contains("--sockets");
        return Plan(DataConnection(), GameConnection(), snapshot, log, sockets, write, output);
    }

    public static int Plan(string dataConnection, string gameConnection, string snapshot, string log, bool sockets, bool write, TextWriter output) {
        if (System.IO.File.Exists(log)) {
            throw new IOException($"{log} exists; a log is never overwritten");
        }
        Dictionary<int, ItemValueRow> old = ReadSnapshot(snapshot);
        Dictionary<int, ItemValueRow> now = ReadDataRows(dataConnection).ToDictionary(entry => entry.Key, entry => Row(entry.Key, entry.Value.Property, entry.Value.Limit));
        ItemSocketTable table = ReadSocketTable(dataConnection);

        using var connection = new MySqlConnection(gameConnection);
        connection.Open();
        using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        Dictionary<long, Job> jobs = ReadJobs(connection, transaction);
        Dictionary<long, string> modified = new();
        List<StoredItem> items = ReadItems(connection, transaction, write, modified);
        ItemValuesPlan.Result plan = ItemValuesPlan.Build(old, now, table, items, jobs, sockets);

        // The log is complete on disk before any row is written.
        using (var writer = new StreamWriter(new FileStream(log, FileMode.CreateNew), new UTF8Encoding(false))) {
            WriteLine(writer, json => {
                json.WriteString("kind", "header");
                json.WriteString("mode", write ? "write" : "dry-run");
                json.WriteBoolean("sockets", sockets);
                json.WriteString("snapshot", Path.GetFileName(snapshot));
                json.WriteString("utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            });
            foreach (ItemChange change in plan.Changes) {
                WriteLine(writer, json => {
                    json.WriteString("kind", "change");
                    Identify(json, change.Item);
                    json.WriteNumber("flag", (int) change.Flag);
                    json.WriteNumber("trades", change.Trades);
                    json.WriteNumber("newFlag", (int) change.NewFlag);
                    json.WriteNumber("newTrades", change.NewTrades);
                    json.WriteBoolean("transferChanged", change.TransferChanged);
                    json.WriteBoolean("socketChanged", change.SocketChanged);
                    json.WriteString("transfer", change.Item.Transfer);
                    json.WriteString("newTransfer", change.NewTransfer);
                    json.WriteString("socket", change.Item.Socket);
                    json.WriteString("newSocket", change.NewSocket);
                    json.WriteString("lastModified", modified.GetValueOrDefault(change.Item.Uid));
                });
            }
            foreach (ItemLeft left in plan.Left) {
                WriteLine(writer, json => {
                    json.WriteString("kind", "leave");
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
                json.WriteNumber("changes", plan.Changes.Count);
                json.WriteNumber("transfer", plan.Changes.Count(change => change.TransferChanged));
                json.WriteNumber("sockets", plan.Changes.Count(change => change.SocketChanged));
                foreach (IGrouping<string, ItemLeft> group in plan.Left.GroupBy(left => left.Reason).OrderBy(group => group.Key)) {
                    json.WriteNumber($"leave:{group.Key}", group.Count());
                }
            });
            writer.Flush();
            ((FileStream) writer.BaseStream).Flush(true);
        }

        output.WriteLine($"item-values: {plan.Checked} items checked, {plan.Changes.Count} to change "
                         + $"({plan.Changes.Count(change => change.TransferChanged)} transfer, {plan.Changes.Count(change => change.SocketChanged)} sockets), "
                         + $"{plan.Left.Count} left: {string.Join(", ", plan.Left.GroupBy(left => left.Reason).OrderBy(group => group.Key).Select(group => $"{group.Key} {group.Count()}"))}");
        output.WriteLine($"item-values: log {log}");
        if (!write) {
            output.WriteLine("item-values: dry run, nothing written (--write writes)");
            return 0;
        }

        int updated = 0;
        foreach (ItemChange change in plan.Changes) {
            updated += Update(connection, transaction, change.Item.Uid, change.Item.Transfer, change.Item.Socket, change.NewTransfer, change.NewSocket);
        }
        if (updated != plan.Changes.Count) {
            transaction.Rollback();
            AppendResult(log, false, updated);
            output.WriteLine($"item-values: {updated} of {plan.Changes.Count} rows matched; rolled back, nothing written");
            return 1;
        }
        transaction.Commit();
        AppendResult(log, true, updated);
        output.WriteLine($"item-values: {updated} items written");
        return 0;
    }

    private static int Restore(string[] args, TextWriter output) {
        string? log = Option(args, "--log");
        if (log == null) {
            return Usage(output);
        }
        return Restore(GameConnection(), log, args.Contains("--write"), output);
    }

    // Puts back the transfer and socket columns of every logged change whose row still holds what the migration wrote;
    // a row changed since is left and counted. Only the log of a write is taken: a dry run's log, or a write's that was
    // rolled back, wrote nothing to put back.
    public static int Restore(string gameConnection, string log, bool write, TextWriter output) {
        var changes = new List<(long Uid, string? Transfer, string? Socket, string? NewTransfer, string? NewSocket)>();
        string? mode = null;
        bool rolledBack = false;
        foreach (string line in System.IO.File.ReadLines(log)) {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            string? kind = root.GetProperty("kind").GetString();
            if (kind == "header") {
                mode = Text(root, "mode");
            } else if (kind == "result" && !root.GetProperty("committed").GetBoolean()) {
                rolledBack = true;
            }
            if (kind != "change") {
                continue;
            }
            changes.Add((root.GetProperty("uid").GetInt64(), Text(root, "transfer"), Text(root, "socket"),
                Text(root, "newTransfer"), Text(root, "newSocket")));
        }

        if (mode != "write" || rolledBack) {
            output.WriteLine($"item-values: {log} is not the log of a committed write ({(rolledBack ? "rolled back" : mode ?? "no header")}); nothing to restore");
            return 1;
        }

        using var connection = new MySqlConnection(gameConnection);
        connection.Open();
        using MySqlTransaction transaction = connection.BeginTransaction(IsolationLevel.RepeatableRead);
        int restored = 0, differ = 0;
        foreach ((long uid, string? transfer, string? socket, string? newTransfer, string? newSocket) in changes) {
            int rows = write
                ? Update(connection, transaction, uid, newTransfer, newSocket, transfer, socket)
                : Matches(connection, transaction, uid, newTransfer, newSocket);
            if (rows == 1) {
                restored++;
            } else {
                differ++;
            }
        }
        if (write) {
            transaction.Commit();
        } else {
            transaction.Rollback();
        }
        output.WriteLine($"item-values: {changes.Count} logged changes, {restored} {(write ? "restored" : "to restore")}, "
                         + $"{differ} changed since or gone (left)");
        if (!write) {
            output.WriteLine("item-values: dry run, nothing written (--write writes)");
        }
        return 0;
    }

    // Sets the two columns where the row still holds the expected ones (JSON compared as values).
    private static int Update(MySqlConnection connection, MySqlTransaction transaction, long uid, string? transfer, string? socket,
            string? newTransfer, string? newSocket) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE `item` SET `Transfer` = @newTransfer, `Socket` = @newSocket "
                              + "WHERE `Id` = @uid AND `Transfer` <=> CAST(@transfer AS JSON) AND `Socket` <=> CAST(@socket AS JSON)";
        command.Parameters.AddWithValue("@uid", uid);
        command.Parameters.AddWithValue("@transfer", (object?) transfer ?? DBNull.Value);
        command.Parameters.AddWithValue("@socket", (object?) socket ?? DBNull.Value);
        command.Parameters.AddWithValue("@newTransfer", (object?) newTransfer ?? DBNull.Value);
        command.Parameters.AddWithValue("@newSocket", (object?) newSocket ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    private static int Matches(MySqlConnection connection, MySqlTransaction transaction, long uid, string? transfer, string? socket) {
        using MySqlCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COUNT(*) FROM `item` "
                              + "WHERE `Id` = @uid AND `Transfer` <=> CAST(@transfer AS JSON) AND `Socket` <=> CAST(@socket AS JSON)";
        command.Parameters.AddWithValue("@uid", uid);
        command.Parameters.AddWithValue("@transfer", (object?) transfer ?? DBNull.Value);
        command.Parameters.AddWithValue("@socket", (object?) socket ?? DBNull.Value);
        return Convert.ToInt32(command.ExecuteScalar());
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

    public static Dictionary<int, ItemValueRow> ReadSnapshot(string path) {
        var rows = new Dictionary<int, ItemValueRow>();
        int expected = -1;
        foreach (string line in System.IO.File.ReadLines(path)) {
            string[] fields = line.Split('\t');
            if (expected < 0) {
                if (fields.Length != 3 || fields[0] != SnapshotHeader) {
                    throw new InvalidDataException($"{path} is not an item-values snapshot");
                }
                expected = int.Parse(fields[2], CultureInfo.InvariantCulture);
                continue;
            }
            if (fields.Length != 3) {
                throw new InvalidDataException($"{path}: bad row {line[..Math.Min(line.Length, 40)]}");
            }
            int id = int.Parse(fields[0], CultureInfo.InvariantCulture);
            rows[id] = Row(id, fields[1], fields[2]);
        }
        if (rows.Count != expected) {
            throw new InvalidDataException($"{path} holds {rows.Count} rows of {expected}");
        }
        return rows;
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
                              + "DATE_FORMAT(`LastModified`, '%Y-%m-%d %H:%i:%s.%f') FROM `item` ORDER BY `Id`"
                              + (forUpdate ? " FOR UPDATE" : string.Empty);
        using MySqlDataReader reader = command.ExecuteReader();
        while (reader.Read()) {
            long uid = reader.GetInt64(0);
            items.Add(new StoredItem(uid, Int(reader, 2), reader.GetInt64(1), Int(reader, 3), (ItemGroup) Int(reader, 4),
                Int(reader, 5), Nullable(reader, 6), Nullable(reader, 7), Nullable(reader, 8)));
            modified[uid] = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);
        }
        return items;
    }

    private static int Int(MySqlDataReader reader, int column) => Convert.ToInt32(reader.GetValue(column), CultureInfo.InvariantCulture);

    private static string? Nullable(MySqlDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static void Identify(Utf8JsonWriter json, StoredItem item) {
        json.WriteNumber("uid", item.Uid);
        json.WriteNumber("itemId", item.ItemId);
        json.WriteNumber("owner", item.OwnerId);
        json.WriteNumber("group", (int) item.Group);
        json.WriteNumber("rarity", item.Rarity);
        json.WriteNumber("amount", item.Amount);
    }

    private static void WriteLine(TextWriter writer, Action<Utf8JsonWriter> write) {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) {
            json.WriteStartObject();
            write(json);
            json.WriteEndObject();
        }
        writer.WriteLine(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    private static void AppendResult(string log, bool committed, int updated) {
        using var writer = new StreamWriter(log, true, new UTF8Encoding(false));
        WriteLine(writer, json => {
            json.WriteString("kind", "result");
            json.WriteBoolean("committed", committed);
            json.WriteNumber("updated", updated);
        });
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Option(string[] args, string name) {
        int index = Array.IndexOf(args, name);
        return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
    }

    private static string DataConnection() => Connection("DATA_DB_NAME");

    private static string GameConnection() => Connection("GAME_DB_NAME");

    // The connection the ingest and the servers build (Program.cs, GameDbModule) from DB_IP, DB_PORT, DB_USER,
    // DB_PASSWORD and the database name.
    private static string Connection(string databaseVariable) {
        string? server = Environment.GetEnvironmentVariable("DB_IP");
        string? port = Environment.GetEnvironmentVariable("DB_PORT");
        string? database = Environment.GetEnvironmentVariable(databaseVariable);
        string? user = Environment.GetEnvironmentVariable("DB_USER");
        string? password = Environment.GetEnvironmentVariable("DB_PASSWORD");
        if (server == null || port == null || database == null || user == null || password == null) {
            throw new ArgumentException($"Database connection information was not set (DB_IP, DB_PORT, {databaseVariable}, DB_USER, DB_PASSWORD)");
        }
        var builder = new MySqlConnectionStringBuilder {
            Server = server, Port = uint.Parse(port, CultureInfo.InvariantCulture), Database = database, UserID = user, OldGuids = true,
        };
        builder[nameof(builder.Password)] = password;
        return builder.ConnectionString;
    }
}
