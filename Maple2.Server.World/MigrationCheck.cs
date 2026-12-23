using System.Reflection;
using Maple2.Database.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Maple2.Server.World;

// The migrations of this build (Maple2.Server.World/Migrations) against the ones the game database has had
// (__EFMigrationsHistory). The servers do not migrate it themselves: an update that was forgotten showed as failed logins.
// Pending: the World does not start. Newer (the database has migrations this build does not know, a server put back to
// an older build): logged, the World starts; an older build mostly runs on added tables and columns, and going back
// after a bad update must stay possible. Null when there is nothing to say.
public sealed record MigrationCheck(string? Pending, string? Newer) {
    private const int NamesShown = 20;

    public static MigrationCheck Of(Ms2Context context) => Compare(Known(), context.Database.GetAppliedMigrations());

    public static IEnumerable<string> Known() => typeof(MigrationCheck).Assembly.GetTypes()
        .Select(type => type.GetCustomAttribute<MigrationAttribute>()?.Id)
        .OfType<string>();

    public static MigrationCheck Compare(IEnumerable<string> known, IEnumerable<string> applied) {
        string[] build = known.Order(StringComparer.Ordinal).ToArray();
        string[] database = applied.Order(StringComparer.Ordinal).ToArray();
        string[] pending = build.Except(database, StringComparer.OrdinalIgnoreCase).ToArray();
        string[] unknown = database.Except(build, StringComparer.OrdinalIgnoreCase).ToArray();
        return new MigrationCheck(
            pending.Length == 0 ? null
                : $"The game database lacks {pending.Length} migration(s) of this build: {Names(pending)}. The World does not start: update the database first. Stop the servers, run `dotnet ef database update` in Maple2.Server.World, then start them again. (The tool: `dotnet tool install --global dotnet-ef`. With docker compose: `docker compose --profile ingest run --rm file-ingest`. A run of the ingest updates it too.)",
            unknown.Length == 0 ? null
                : $"The game database is newer than this build: it has {unknown.Length} migration(s) this build does not know: {Names(unknown)}. Use the build the database was updated for, or expect errors where the tables differ.");
    }

    private static string Names(string[] names) => names.Length <= NamesShown
        ? string.Join(", ", names)
        : $"{string.Join(", ", names.Take(3))}, ... {string.Join(", ", names.TakeLast(3))}";
}
