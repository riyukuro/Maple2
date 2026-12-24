using Maple2.Database.Context;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Tools;
using MySqlConnector;

namespace Maple2.File.Ingest.Helpers;

// "check-setup database" and "check-setup data": what .env says, tried out in seconds and without a change to anything.
// "check-setup tools" installs dotnet-ef when it is missing. setup.ps1 asks again or stops by the exit code; an operator can
// run them by hand. One line per finding.
public static class SetupCheck {
    public const string CommandName = "check-setup";

    // 1 is what "dotnet run" ends with when the build fails, so no check uses it.
    public const int Good = 0, Wrong = 2, NoAnswer = 3, LoginRefused = 4;

    public static int Run(string[] args, TextWriter log) => args switch {
        ["database"] => Database(log),
        ["data"] => Data(log),
        ["tools"] => Tools(log),
        _ => Usage(log),
    };

    private static int Usage(TextWriter log) {
        log.WriteLine($"usage: {CommandName} database | data | tools");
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

    private static int Database(TextWriter log) {
        if (DatabaseSettings.Problem() is { } problem) {
            log.WriteLine(problem);
            return Wrong;
        }
        try {
            using var connection = new MySqlConnection(new MySqlConnectionStringBuilder(DatabaseSettings.ServerConnection()) { ConnectionTimeout = 10, Pooling = false }.ConnectionString);
            connection.Open();
            if (VersionProblem(connection.ServerVersion) is { } version) {
                log.WriteLine(version);
                return Wrong;
            }
            log.WriteLine($"MySQL {connection.ServerVersion} answers and takes the login.");
            return Good;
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
        string? played = Maple2.Model.Metadata.ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
        if (played != null) {
            if (!System.IO.File.Exists(played)) {
                log.WriteLine($"MS2_PLAYED_CLIENT_XML is set, but there is no file at path: {played}");
                return Wrong;
            }
            using var reader = new M2dReader(played);
            if (PackTables.PlayedLocaleWarning(PackTables.RegionFolders(reader.Files.Select(file => file.Name)), locale) is { } warning) {
                log.WriteLine(warning);
                return Wrong;
            }
        }
        log.WriteLine($"The data folder has every file the ingest reads; region {locale}{(played == null ? "" : ", with the played client's Xml.m2d")}.");
        return Good;
    }
}
