namespace Maple2.File.Ingest;

// The tables `--only` takes, by their names in the database and by plainer ones.
public static class ImportTables {
    public const string Option = "--only";

    // In the order of the import.
    public static readonly string[] All = [
        "trigger", "item", "npc", "server-table", "ai", "additional-effect", "animation", "pet", "map", "ugcmap", "exportedugcmap",
        "ride", "script", "skill", "table", "achievement", "function-cube", "ban-word", "nif", "nxs-mesh", "map-entity", "quest",
        "map-data",
    ];

    // The other names. What a server owner calls shops, drops and events are rows of the server tables.
    public static readonly IReadOnlyDictionary<string, string[]> Names = new Dictionary<string, string[]> {
        ["triggers"] = ["trigger"],
        ["items"] = ["item"],
        ["npcs"] = ["npc"],
        ["monsters"] = ["npc"],
        ["server-tables"] = ["server-table"],
        ["shops"] = ["server-table"],
        ["drops"] = ["server-table"],
        ["events"] = ["server-table"],
        ["effects"] = ["additional-effect"],
        ["additional-effects"] = ["additional-effect"],
        ["animations"] = ["animation"],
        ["pets"] = ["pet"],
        ["maps"] = ["map", "map-entity", "map-data"],
        ["rides"] = ["ride"],
        ["mounts"] = ["ride"],
        ["scripts"] = ["script"],
        ["skills"] = ["skill"],
        ["tables"] = ["table"],
        ["achievements"] = ["achievement"],
        ["trophies"] = ["achievement"],
        ["quests"] = ["quest"],
    };

    // The tables named in the arguments: `--only items,npcs`, `--only=items,npcs`, also more than once. Null without the
    // option; `problem` when a name is none, or none is given.
    public static IReadOnlySet<string>? Read(IReadOnlyList<string> args, out string? problem) {
        problem = null;
        HashSet<string>? tables = null;
        for (int i = 0; i < args.Count; i++) {
            string? value;
            if (args[i] == Option) {
                value = i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[++i] : null;
            } else if (args[i].StartsWith(Option + "=", StringComparison.Ordinal)) {
                value = args[i][(Option.Length + 1)..];
            } else {
                continue;
            }
            tables ??= [];
            string[] names = value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
            if (names.Length == 0) {
                problem = $"{Option} names no table. {Known}";
                return tables;
            }
            foreach (string name in names.Select(name => name.ToLowerInvariant())) {
                if (Names.TryGetValue(name, out string[]? known)) {
                    tables.UnionWith(known);
                } else if (All.Contains(name)) {
                    tables.Add(name);
                } else {
                    problem = $"{Option}: there is no table \"{name}\". {Known}";
                    return tables;
                }
            }
        }
        return tables;
    }

    private static string Known => $"The tables are {string.Join(", ", All)}; also {string.Join(", ", Names.Keys)}. Example: {Option} items,npcs";
}
