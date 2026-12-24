using Maple2.Database.Context;
using MySqlConnector;

namespace Maple2.File.Ingest.Helpers;

// The ingest drops DATA_DB_NAME when its layout changed (or with --drop-data). An older setup allowed one name for both
// databases, and two names are easily swapped in .env: the accounts and characters are then in the database the ingest
// drops. So it looks there first, and stops when it finds one.
public static class GameDatabaseGuard {
    private const string DefaultData = "maple-data", DefaultGame = "game-server"; // .env.example

    // Null when DATA_DB_NAME may be dropped. The connection is one to the server, without a database.
    public static string? Problem(MySqlConnection connection, string data) => HasPlayers(connection, data)
        ? $"DATA_DB_NAME is '{data}' in .env, but that MySQL database holds accounts or characters, and the ingest empties DATA_DB_NAME. " +
          $"Nothing was changed. When these are your characters, set GAME_DB_NAME={data} and give DATA_DB_NAME a new name. {DatabaseSettings.TwoDatabases}"
        : null;

    // A row in the account or the character table of the game database. No such database or table: none.
    public static bool HasPlayers(MySqlConnection connection, string database) {
        var tables = new List<string>();
        using (MySqlCommand find = connection.CreateCommand()) {
            // MySQL on Windows and macOS takes a name in any case.
            find.CommandText = "SELECT TABLE_SCHEMA, TABLE_NAME FROM information_schema.TABLES WHERE LOWER(TABLE_NAME) IN ('account', 'character') " +
                               "AND (TABLE_SCHEMA = @name OR (@@lower_case_table_names <> 0 AND LOWER(TABLE_SCHEMA) = LOWER(@name)))";
            find.Parameters.AddWithValue("@name", database);
            using MySqlDataReader reader = find.ExecuteReader();
            while (reader.Read()) {
                tables.Add($"{Quote(reader.GetString(0))}.{Quote(reader.GetString(1))}");
            }
        }
        foreach (string table in tables) {
            using MySqlCommand rows = connection.CreateCommand();
            rows.CommandText = $"SELECT EXISTS(SELECT 1 FROM {table})";
            if (Convert.ToInt64(rows.ExecuteScalar()) != 0) {
                return true;
            }
        }
        return false;
    }

    // Two names that lose nothing, for settings that are equal, swapped or missing: a database with characters stays the
    // game database, and the data gets a database without any. The two models share table names (item, quest), so a shared
    // database without characters is used for neither.
    public static (string Data, string Game) Suggest(string? data, string? game, Func<string, bool> hasPlayers) {
        data ??= DefaultData;
        game ??= DefaultGame;
        if (string.Equals(data, game, StringComparison.OrdinalIgnoreCase)) {
            game = hasPlayers(data) ? data : Named(data, "-game", 1);
            return (Free(data, game, hasPlayers), game);
        }
        if (!hasPlayers(data)) {
            return (data, game);
        }
        return hasPlayers(game) ? (Free(game, game, hasPlayers), game) : (Free(data, data, hasPlayers), data);
    }

    private static string Free(string name, string game, Func<string, bool> hasPlayers) {
        for (int i = 1; ; i++) {
            string free = Named(name, "-data", i);
            if (!string.Equals(free, game, StringComparison.OrdinalIgnoreCase) && !hasPlayers(free)) {
                return free;
            }
        }
    }

    // MySQL takes at most 64 characters.
    private static string Named(string name, string ending, int number) => name[..Math.Min(name.Length, 50)] + ending + (number == 1 ? "" : number);

    private static string Quote(string name) => $"`{name.Replace("`", "``")}`";
}
