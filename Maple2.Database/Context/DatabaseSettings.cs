using System;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;

namespace Maple2.Database.Context;

// The database settings of .env, read the same way by the ingest, the servers and the migrations (dotnet ef).
// Two databases: DATA_DB_NAME holds the game data the ingest makes from the client's files, and the ingest drops it and
// makes it again when its layout changes. GAME_DB_NAME holds the accounts and characters. With one name for both, an
// ingest would drop the characters, so equal names stop everything that reads them.
public static class DatabaseSettings {
    public const string DataVariable = "DATA_DB_NAME";
    public const string GameVariable = "GAME_DB_NAME";

    public const string TwoDatabases = "DATA_DB_NAME (the game data, made by Maple2.File.Ingest) and GAME_DB_NAME (the accounts and characters) are two databases, and their names must differ.";

    private static readonly string[] Server = ["DB_IP", "DB_PORT", "DB_USER", "DB_PASSWORD"];

    // What is wrong with the settings, as one line; null when nothing is. A program prints it at its start and ends.
    public static string? Problem() => Problem(DataVariable, GameVariable);

    // The same when only the named databases are needed. An empty value counts as missing (.NET removes such a variable).
    public static string? Problem(params string[] databaseVariables) => Missing(Server.Concat(databaseVariables)) ?? PortProblem() ?? SameName();

    // What is wrong with the settings of the MySQL server alone, and with the names of the two databases alone.
    public static string? ServerProblem() => Missing(Server) ?? PortProblem();
    public static string? NamesProblem() => Missing([DataVariable, GameVariable]) ?? SameName();

    // A database's name; null without one.
    public static string? Name(string databaseVariable) => Read(databaseVariable);

    private static string? Missing(IEnumerable<string> names) {
        List<string> missing = names.Where(name => Read(name) == null).ToList();
        return missing.Count == 0 ? null
            : $"Database connection information was not set: {string.Join(", ", missing)} {(missing.Count == 1 ? "has" : "have")} no value in .env (.env.example shows every line). {TwoDatabases}";
    }

    private static string? PortProblem() => ushort.TryParse(Read("DB_PORT"), NumberStyles.None, CultureInfo.InvariantCulture, out _) ? null
        : $"DB_PORT '{Read("DB_PORT")}' in .env is not a port number (MySQL listens on 3306 unless it was set up otherwise).";

    // MySQL on Windows keeps database names in lower case: two names that differ in case only are one database there.
    private static string? SameName() => Read(DataVariable) is { } data && string.Equals(data, Read(GameVariable), StringComparison.OrdinalIgnoreCase)
        ? $"DATA_DB_NAME and GAME_DB_NAME are both '{data}' in .env. {TwoDatabases}"
        : null;

    // The connection string of the database the variable names.
    public static string Connection(string databaseVariable) {
        if (Problem(databaseVariable) is { } problem) {
            throw new ArgumentException(problem);
        }
        return ConnectionTo(Read(databaseVariable));
    }

    // The connection string of the MySQL server without a database, for a check before the databases exist.
    public static string ServerConnection() {
        if (ServerProblem() is { } problem) {
            throw new ArgumentException(problem);
        }
        return ConnectionTo(null);
    }

    // The builder quotes a value that needs it, so a password may hold any character (a ';' used to end it).
    private static string ConnectionTo(string? database) {
        var builder = new DbConnectionStringBuilder {
            ["Server"] = Read("DB_IP")!,
            ["Port"] = Read("DB_PORT")!,
            ["User"] = Read("DB_USER")!,
            ["Password"] = Environment.GetEnvironmentVariable("DB_PASSWORD")!,
            ["oldguids"] = "true",
        };
        if (database != null) {
            builder["Database"] = database;
        }
        return builder.ConnectionString;
    }

    // A password of spaces is one; every other value is trimmed.
    private static string? Read(string name) {
        string? value = Environment.GetEnvironmentVariable(name);
        if (name == "DB_PASSWORD") {
            return string.IsNullOrEmpty(value) ? null : value;
        }
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
