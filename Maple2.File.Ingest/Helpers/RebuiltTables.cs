namespace Maple2.File.Ingest.Helpers;

// The server tables the fork can build itself instead of reading the server pack's file. MS2_REBUILT_TABLES names the
// ones to build, comma separated ("userStat", or "all"). Unset, empty or 0: every table comes from the pack, as before.
// An unknown name stops the ingest, so a typo does not silently ingest the other source.
public sealed class RebuiltTables {
    public const string Option = "MS2_REBUILT_TABLES";
    // The 13 userStat files (base stats per job and level): PlayerBaseStats.
    public const string UserStat = "userStat";

    public static readonly IReadOnlyList<string> Names = [UserStat];
    public static readonly RebuiltTables None = new([]);

    private readonly HashSet<string> tables;

    private RebuiltTables(IEnumerable<string> tables) {
        this.tables = new HashSet<string>(tables, StringComparer.OrdinalIgnoreCase);
    }

    public bool Any => tables.Count > 0;

    public bool Has(string table) => tables.Contains(table);

    public static RebuiltTables Parse(string? value) {
        string[] parts = (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || parts is ["0"]) {
            return None;
        }
        if (parts.Length == 1 && parts[0].Equals("all", StringComparison.OrdinalIgnoreCase)) {
            return new RebuiltTables(Names);
        }
        foreach (string part in parts) {
            if (!Names.Contains(part, StringComparer.OrdinalIgnoreCase)) {
                throw new ArgumentException($"{Option} does not know '{part}'; it takes all or a comma separated list of: {string.Join(", ", Names)}");
            }
        }
        return new RebuiltTables(parts);
    }

    public override string ToString() => string.Join(", ", Names.Where(Has));
}
