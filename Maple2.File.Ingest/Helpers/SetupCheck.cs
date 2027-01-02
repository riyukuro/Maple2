using Maple2.Database.Context;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using MySqlConnector;

namespace Maple2.File.Ingest.Helpers;

// "check-setup database" and "check-setup data": what .env says, tried out in seconds and without a change to anything.
// "check-setup names" writes the two database names that lose nothing, as lines of .env, when the ones there are wrong.
// "check-setup tools" installs dotnet-ef when it is missing. setup.ps1 asks again or stops by the exit code; an operator can
// run them by hand. One line per finding.
public static class SetupCheck {
    public const string CommandName = "check-setup";

    // 1 is what "dotnet run" ends with when the build fails, so no check uses it.
    public const int Good = 0, Wrong = 2, NoAnswer = 3, LoginRefused = 4, Names = 5;

    public static int Run(string[] args, TextWriter log) => args switch {
        ["database"] => Database(log),
        ["names"] => SuggestNames(log),
        ["data"] => Data(log),
        ["tools"] => Tools(log),
        _ => Usage(log),
    };

    private static int Usage(TextWriter log) {
        log.WriteLine($"usage: {CommandName} database | names | data | tools");
        return Wrong;
    }

    private static int Tools(TextWriter log) {
        try {
            DotnetTool.EnsureEf();
            return Good;
        } catch (Exception ex) {
            log.WriteLine(ex.Message);
            return Wrong;
        }
    }

    private static int Database(TextWriter log) => WithServer(log, connection => {
        if (VersionProblem(connection.ServerVersion) is { } version) {
            log.WriteLine(version);
            return Wrong;
        }
        log.WriteLine($"MySQL {connection.ServerVersion} answers and takes the login.");
        if ((DatabaseSettings.NamesProblem() ?? GameDatabaseGuard.Problem(connection, DatabaseSettings.Name(DatabaseSettings.DataVariable)!)) is { } names) {
            log.WriteLine(names);
            return Names;
        }
        return Good;
    });

    private static int SuggestNames(TextWriter log) => WithServer(log, connection => {
        (string data, string game) = GameDatabaseGuard.Suggest(DatabaseSettings.Name(DatabaseSettings.DataVariable), DatabaseSettings.Name(DatabaseSettings.GameVariable),
            name => GameDatabaseGuard.HasPlayers(connection, name));
        log.WriteLine($"{DatabaseSettings.DataVariable}={data}");
        log.WriteLine($"{DatabaseSettings.GameVariable}={game}");
        return Good;
    });

    // The ingest's own check, before it reads a pack or changes a database; true when it may go on.
    public static bool MayIngest(TextWriter log, bool dropData = false) {
        if (DatabaseSettings.Problem() is { } problem) {
            log.WriteLine(problem);
            return false;
        }
        return Good == WithServer(log, connection => {
            if (GameDatabaseGuard.Problem(connection, DatabaseSettings.Name(DatabaseSettings.DataVariable)!) is { } players) {
                log.WriteLine(players);
                return Names;
            }
            if (!dropData && OtherClient() is { } otherClient) {
                log.WriteLine(otherClient);
                return Names;
            }
            return Good;
        });
    }

    // The line when the metadata database holds the data of the other client; null also when it is not there yet.
    private static string? OtherClient() {
        string connection = DatabaseSettings.Connection(DatabaseSettings.DataVariable);
        try {
            using var context = new MetadataContext(new DbContextOptionsBuilder().UseMySql(connection, ServerVersion.AutoDetect(connection)).Options);
            return MetadataClientVersion.IngestProblem(context, ClientVersion.Number);
        } catch (MySqlException ex) when (ex.ErrorCode is MySqlErrorCode.UnknownDatabase or MySqlErrorCode.NoSuchTable) {
            return null;
        }
    }

    private static int WithServer(TextWriter log, Func<MySqlConnection, int> check) {
        if (DatabaseSettings.ServerProblem() is { } problem) {
            log.WriteLine(problem);
            return Wrong;
        }
        try {
            using var connection = new MySqlConnection(new MySqlConnectionStringBuilder(DatabaseSettings.ServerConnection()) { ConnectionTimeout = 10, Pooling = false }.ConnectionString);
            connection.Open();
            return check(connection);
        } catch (MySqlException ex) {
            (int code, string reason) = Reason(ex.ErrorCode, ex.Message);
            log.WriteLine(reason);
            return code;
        }
    }

    // MySQL 8 is needed (the tables use its collations and functions); MariaDB reports itself as 5.5.5-10.x or 11.x-MariaDB.
    public static string? VersionProblem(string version) {
        if (version.Contains("MariaDB", StringComparison.OrdinalIgnoreCase)) {
            return $"This is MariaDB ({version}); the server needs MySQL 8.";
        }
        return int.TryParse(version.Split('.')[0], out int major) && major >= 8 ? null : $"This is MySQL {version}; the server needs MySQL 8.";
    }

    public static (int Code, string Reason) Reason(MySqlErrorCode error, string message) => error switch {
        MySqlErrorCode.UnableToConnectToHost => (NoAnswer, $"No MySQL server answers at DB_IP and DB_PORT: {message}"),
        MySqlErrorCode.AccessDenied => (LoginRefused, $"MySQL refuses DB_USER and DB_PASSWORD: {message}"),
        _ => (Wrong, $"MySQL answers with an error: {message}"),
    };

    private static int Data(TextWriter log) {
        if (!Locale.TryRead(out string locale, out string localeError)) {
            log.WriteLine(localeError);
            return Wrong;
        }
        if (ClientVersion.Problem() is { } versionError) {
            log.WriteLine(versionError);
            return Wrong;
        }
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrWhiteSpace(root)) {
            log.WriteLine("MS2_DATA_FOLDER has no value in .env");
            return Wrong;
        }
        List<string> missing = DataPack.AllFiles().Where(file => !System.IO.File.Exists(Path.Combine(root, file))).ToList();
        if (missing.Count > 0) {
            log.WriteLine($"MS2_DATA_FOLDER ({root}) lacks {string.Join(", ", missing)}");
            return Wrong;
        }
        if (DataPack.XmlProblem(Path.Combine(root, "Xml.m2d")) is { } xml) {
            log.WriteLine(xml);
            return Wrong;
        }
        string? played = Maple2.Model.Metadata.ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
        if (played != null) {
            if (!System.IO.File.Exists(played)) {
                log.WriteLine($"MS2_PLAYED_CLIENT_XML is set, but there is no file at path: {played}");
                return Wrong;
            }
            if (ClientVersion.IsGms2 && DataPack.KoreanClientProblem(played) is { } korean) {
                log.WriteLine(korean);
                return Wrong;
            }
            using var reader = new M2dReader(played);
            if (PackTables.PlayedLocaleWarning(PackTables.RegionFolders(reader.Files.Select(file => file.Name)), locale) is { } warning) {
                log.WriteLine(warning);
                return Wrong;
            }
        }
        IReadOnlyList<string> overlay = PlayedClientOverlay.Dirs(Environment.GetEnvironmentVariable(PlayedClientOverlay.Option));
        string language = Environment.GetEnvironmentVariable(PackLanguages.Option) ?? "";
        if (PackLanguages.Problem(Path.Combine(root, "Xml.m2d"), played, PlayedClientOverlay.Files(overlay).Keys, language.ToLower()) is { } languageProblem) {
            log.WriteLine(languageProblem);
            return Wrong;
        }
        log.WriteLine($"The data folder has every file the ingest reads; region {locale}{(played == null ? "" : ", with the played client's Xml.m2d")}.");
        return Good;
    }
}
