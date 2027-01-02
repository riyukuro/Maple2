using System.Globalization;
using MySqlConnector;

namespace Maple2.File.Ingest.Helpers;

// One import a metadata database. Two at once each empty and fill the same tables: the full import commits table by
// table, so the second one's rows stand beside the first one's checksums, and the next import leaves out what it takes
// for done. The import holds a named MySQL lock (GET_LOCK) on a connection of its own until the process ends; a second
// one is refused before it has changed anything.
//
// The lock is the connection's: MySQL frees it at once when the process ends in any way. The connection names no
// database, as the import makes and drops it.
public sealed class ImportLock : IDisposable {
    // Lock names have at most 64 characters. MySQL on Windows keeps database names in lower case.
    private const string Name = "CONCAT('maple2-import-', MD5(LOWER(@database)))";

    // The connection says nothing while the import works, and MySQL ends a silent one after 8 hours.
    private const int IdleSeconds = 7 * 24 * 60 * 60;

    private readonly MySqlConnection connection;

    private ImportLock(MySqlConnection connection) {
        this.connection = connection;
    }

    // The lock on the database, or null with the reason when another import holds it.
    public static ImportLock? Take(string serverConnection, string database, out string? problem) {
        // Not pooled: closed must be closed.
        var connection = new MySqlConnection(new MySqlConnectionStringBuilder(serverConnection) { Pooling = false, ConnectionTimeout = 10 }.ConnectionString);
        try {
            connection.Open();
            Scalar(connection, $"SET SESSION wait_timeout = {IdleSeconds}", database);
            if (Scalar(connection, $"SELECT GET_LOCK({Name}, 0)", database) == 1) {
                problem = null;
                return new ImportLock(connection);
            }
            long? holder = Scalar(connection, $"SELECT IS_USED_LOCK({Name})", database);
            problem = $"Another import is writing to the database {database} (MySQL connection {holder}): this one does not start, and nothing was changed. " +
                      "Wait until the other one is done, or set another DATA_DB_NAME.";
            connection.Dispose();
            return null;
        } catch {
            connection.Dispose();
            throw;
        }
    }

    private static long? Scalar(MySqlConnection connection, string sql, string database) {
        using MySqlCommand command = connection.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("@database", database);
        object? value = command.ExecuteScalar();
        return value is null or DBNull ? null : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    }

    public void Dispose() => connection.Dispose();
}
