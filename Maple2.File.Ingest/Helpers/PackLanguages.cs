using Maple2.File.IO;

namespace Maple2.File.Ingest.Helpers;

// The languages a client's Xml.m2d has the names in (string/<language>/, or <language>/).
// The parser opens those files by LANGUAGE alone and fails on a missing one, with a stack trace and after the first tables.
public static class PackLanguages {
    public const string Option = "LANGUAGE";

    // What the parser opens by that language in the data folder's pack. The pack also has folders with a part of them.
    private static readonly string[] DataFiles = ["itemname.xml", "setitemname.xml", "npcname.xml", "mapname.xml", "interactname.xml", "stringfishname.xml"];

    // And in the played client's: the names of its own maps. Items and npcs are named by its region's folder.
    private static readonly string[] PlayedFiles = ["mapname.xml"];

    public static string? DataProblem(IEnumerable<string> entries, string path, string language) => Problem(entries, path, language, DataFiles);

    public static string? PlayedProblem(IEnumerable<string> entries, string path, string language) => Problem(entries, path, language, PlayedFiles);

    // Both packs of an import, opened and closed again: Windows refuses a second open of a pack. added: the names of the
    // overlay's files, which are read over the played client's.
    public static string? Problem(string dataPath, string? playedPath, IEnumerable<string> added, string language) {
        string? problem = DataProblem(Names(dataPath), dataPath, language);
        return problem != null || playedPath == null || PlayedClientOverlay.SameFile(playedPath, dataPath)
            ? problem
            : PlayedProblem(Names(playedPath).Concat(added), playedPath, language);
    }

    private static string[] Names(string path) {
        using var reader = new M2dReader(path);
        return reader.Files.Select(file => file.Name).ToArray();
    }

    private static string? Problem(IEnumerable<string> entries, string path, string language, string[] needed) {
        string[] has = Of(entries, needed);
        if (has.Contains(language)) {
            return null;
        }
        string others = has.Length switch {
            0 => "nor in any other",
            1 => $"only in {has[0]}",
            _ => $"only in {string.Join(", ", has[..^1])} and {has[^1]}",
        };
        return $"{Option} is \"{language}\", but {path} does not have the names in that language, {others}.";
    }

    // The languages whose folder has every one of the files.
    private static string[] Of(IEnumerable<string> entries, string[] needed) => entries
        .Select(name => name.Split('/'))
        .Where(parts => (parts.Length == 2 || (parts.Length == 3 && parts[0] == "string")) && needed.Contains(parts[^1]))
        .GroupBy(parts => parts[^2], parts => parts[^1])
        .Where(folder => folder.Distinct().Count() == needed.Length)
        .Select(folder => folder.Key).Order(StringComparer.Ordinal).ToArray();
}
