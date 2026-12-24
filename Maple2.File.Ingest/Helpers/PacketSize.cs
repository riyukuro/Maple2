using MySqlConnector;

namespace Maple2.File.Ingest.Helpers;

// MySQL takes no packet over max_allowed_packet, and the ingest writes large rows (map data, navmeshes). Only an administrator
// (root) may raise it; another user's ingest goes on with what the server has.
public static class PacketSize {
    internal const long Wanted = 256L * 1024 * 1024;

    // ER_SPECIFIC_ACCESS_DENIED_ERROR.
    private const int NoPrivilege = 1227;

    // What to tell the operator; null when the server takes large packets.
    public static string? Raise(MySqlConnection connection) {
        long has = Read(connection);
        if (has >= Wanted) {
            return null;
        }
        try {
            using var command = new MySqlCommand($"SET GLOBAL max_allowed_packet={Wanted}", connection);
            command.ExecuteNonQuery();
            return null;
        } catch (MySqlException ex) when (ex.Number == NoPrivilege) {
            return $"DB_USER may not raise MySQL's max_allowed_packet, which is {has / (1024 * 1024)} MB. When the ingest stops at a packet " +
                   "that is too large, set max_allowed_packet=256M in MySQL's own settings (my.ini or my.cnf) and restart MySQL.";
        }
    }

    internal static long Read(MySqlConnection connection) {
        using var command = new MySqlCommand("SELECT @@global.max_allowed_packet", connection);
        return Convert.ToInt64(command.ExecuteScalar());
    }
}
