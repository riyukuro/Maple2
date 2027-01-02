using System.Text.Json;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.IO.Crypto.Stream;

namespace Maple2.File.Ingest.Helpers;

// The game's own pack for one that a server pack may have been merged into: the one a setting names, else the one the
// links beside it lead to, as the tool's merge leaves them. What cannot be told is a problem, and nothing is imported
// then: a changed pack taken for the game's own is neither checked nor wholly taken over.
public static class UnchangedPack {
    public const string DataOption = "MS2_DATA_FOLDER_UNCHANGED";
    public const string PlayedOption = "MS2_PLAYED_CLIENT_XML_UNCHANGED";
    private const string PackOption = "DATA_PACK";

    // what: the kind of files in the folders, for the messages ("skill").
    public static string? OfData(string path, string what, string[] folders, Func<string, string?> setting, List<string> problems) {
        string? named = Set(setting(DataOption));
        return Of(path, named == null ? null : Path.Combine(named, Path.GetFileName(path)), DataOption, file => Path.GetDirectoryName(Path.GetFullPath(file))!,
            what, folders, setting, problems);
    }

    public static string? OfPlayed(string path, string what, string[] folders, Func<string, string?> setting, List<string> problems) =>
        Of(path, Set(setting(PlayedOption)), PlayedOption, file => file, what, folders, setting, problems);

    private static string? Set(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    // Null when the pack is the game's own, or when nothing says it is not. asValue: what the option has to be to name a file.
    private static string? Of(string path, string? named, string option, Func<string, string> asValue, string what, string[] folders,
                              Func<string, string?> setting, List<string> problems) {
        if (named != null) {
            if (!System.IO.File.Exists(named)) {
                problems.Add($"{option}: there is no file at path: {named}");
                return null;
            }
            return PlayedClientOverlay.SameFile(Real(named), Real(path)) ? null : named;
        }
        string[] candidates = Beside(path);
        if (Set(setting(PackOption)) is not { } pack) {
            // Somebody may keep the packs of two versions side by side with links, so without the pack the links say
            // only that there is a question, not its answer.
            if (candidates.Length > 0 && candidates.Min(other => Count(path, other, folders)) is > 0 and int files) {
                problems.Add($"{path} has {files} {what} files that {string.Join(" and ", candidates)} has not, or not the same. " +
                             $"If a server pack was merged into it, set {PackOption} to the folder of the built pack. " +
                             $"If you changed it yourself, set {option} to the one without the changes, for example {option}={asValue(candidates[0])}. " +
                             $"If it is the game's own, of another version, set {option}={asValue(path)}");
            }
            return null;
        }
        if (candidates.Length == 1) {
            return candidates[0];
        }
        if (PackChanges(pack, folders, out string? problem)) {
            problems.Add(candidates.Length == 0
                ? $"{PackOption} changes {what} files, and nothing leads from {path} to the game's own. If it is the game's own, the pack's changes are not in it: " +
                  $"import the folder that the tool's merge wrote. If it is the merged one, set {option} to the one the pack was merged into"
                : $"{PackOption} changes {what} files, and the links beside {path} lead to more than one that could be the game's own " +
                  $"({string.Join(", ", candidates)}): set {option} to the one the pack was merged into, for example {option}={asValue(candidates[0])}");
        } else if (problem != null) {
            problems.Add(problem);
        }
        return null;
    }

    private static int Count(string path, string other, string[] folders) {
        using var now = new M2dReader(path);
        using var before = new M2dReader(other);
        return folders.Sum(folder => Changed(now, path, before, other, folder, []).Count);
    }

    // A path with every link in it followed.
    private static string Real(string path) {
        path = Path.GetFullPath(path);
        FileSystemInfo? target = Directory.Exists(path) ? Directory.ResolveLinkTarget(path, true) : System.IO.File.ResolveLinkTarget(path, true);
        path = target?.FullName ?? path;
        return Path.GetDirectoryName(path) is { } parent ? Path.Combine(Real(parent), Path.GetFileName(path)) : path;
    }

    // The packs of this name in the folders that the files beside it are linked to: merge writes only the packs that it
    // changed, the others are links to the game's. Where the pack is a link itself, the files beside its target count.
    // A merge leaves most files of a pack as they are, whatever it changes: a pack that has few of them is another client's.
    private static string[] Beside(string path) {
        path = Real(path);
        string folder = Path.GetDirectoryName(path)!;
        string[] linked = new DirectoryInfo(folder).EnumerateFileSystemInfos()
            .Where(entry => entry.LinkTarget != null)
            .Select(entry => Path.Combine(Path.GetDirectoryName(Path.GetFullPath(entry.LinkTarget!, folder))!, Path.GetFileName(path)))
            .Where(candidate => System.IO.File.Exists(candidate) && !PlayedClientOverlay.SameFile(Real(candidate), path))
            .DistinctBy(Real).Order(StringComparer.Ordinal).ToArray();
        if (linked.Length == 0) {
            return linked;
        }
        using var reader = new M2dReader(path);
        Dictionary<string, (ulong, ulong)> sizes = Sizes(reader);
        return linked.Where(candidate => {
            using var other = new M2dReader(candidate);
            return Sizes(other).Count(file => sizes.TryGetValue(file.Key, out (ulong, ulong) size) && size == file.Value) * 2 >= sizes.Count;
        }).ToArray();

        static Dictionary<string, (ulong, ulong)> Sizes(M2dReader pack) => pack.Files.GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(same => same.Key, same => ((ulong) same.Last().FileHeader.FileSize, (ulong) same.Last().FileHeader.EncodedFileSize), StringComparer.OrdinalIgnoreCase);
    }

    // Whether the built pack changes a file of one of the folders: rows of one, or a whole one.
    private static bool PackChanges(string pack, string[] folders, out string? problem) {
        problem = null;
        string list = Path.Combine(pack, "list.json");
        bool InFolders(string? name) => name != null && folders.Any(folder => name.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        try {
            using JsonDocument document = JsonDocument.Parse(System.IO.File.ReadAllText(list));
            foreach (JsonElement file in document.RootElement.GetProperty("files").EnumerateArray()) {
                if (file.TryGetProperty("entry", out JsonElement entry) && InFolders(entry.GetString())) {
                    return true;
                }
                if (!file.TryGetProperty("rows", out JsonElement isRows) || isRows.ValueKind != JsonValueKind.True) {
                    continue;
                }
                string hash = file.GetProperty("sha256").GetString() ?? string.Empty;
                if (hash.Length != 64 || !hash.All(char.IsAsciiHexDigitLower)) {
                    throw new FormatException($"file {hash} has no hash in small letters");
                }
                using JsonDocument rows = JsonDocument.Parse(System.IO.File.ReadAllText(Path.Combine(pack, "files", hash)));
                if (rows.RootElement.GetProperty("changes").EnumerateArray().Any(change => InFolders(change.GetProperty("file").GetString()))) {
                    return true;
                }
            }
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException) {
            problem = $"{PackOption}: {list} is no list of a built pack: {ex.Message}";
        }
        return false;
    }

    // The files of a folder that are new or say something else than the game's. Those the pack did not touch are stored the same.
    public static List<PackFileEntry> Changed(M2dReader now, string nowPath, M2dReader before, string beforePath, string folder, HashSet<string> leftOut) {
        using var nowFile = System.IO.File.OpenHandle(nowPath, share: FileShare.ReadWrite);
        using var beforeFile = System.IO.File.OpenHandle(beforePath, share: FileShare.ReadWrite);
        Dictionary<string, PackFileEntry> stock = before.Files.Where(file => file.Name.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            .GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(same => same.Key, same => same.Last(), StringComparer.OrdinalIgnoreCase);
        return now.Files.Where(file => file.Name.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && !leftOut.Contains(file.Name))
            .Where(file => !stock.TryGetValue(file.Name, out PackFileEntry? old) || (!SameStored(nowFile, file.FileHeader, beforeFile, old.FileHeader)
                && !now.GetBytes(file).AsSpan().SequenceEqual(before.GetBytes(old))))
            .ToList();
    }

    private static bool SameStored(Microsoft.Win32.SafeHandles.SafeFileHandle a, IPackFileHeader left, Microsoft.Win32.SafeHandles.SafeFileHandle b, IPackFileHeader right) {
        if (left.EncodedFileSize != right.EncodedFileSize || left.FileSize != right.FileSize || left.BufferFlag != right.BufferFlag) {
            return false;
        }
        return Stored(a, left).AsSpan().SequenceEqual(Stored(b, right));
    }

    private static byte[] Stored(Microsoft.Win32.SafeHandles.SafeFileHandle pack, IPackFileHeader header) {
        var bytes = new byte[header.EncodedFileSize];
        for (int read = 0; read < bytes.Length;) {
            int count = RandomAccess.Read(pack, bytes.AsSpan(read), (long) header.Offset + read);
            if (count == 0) {
                throw new EndOfStreamException("The pack ends inside one of its files");
            }
            read += count;
        }
        return bytes;
    }
}
