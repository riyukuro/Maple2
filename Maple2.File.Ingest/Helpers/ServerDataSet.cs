using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;

namespace Maple2.File.Ingest.Helpers;

// The fork's own server data: the server pack files the KMS ingest reads (the AI files and the server tables that
// have no client counterpart, see FORK.md), extracted once from a Server.m2d into a directory and pinned by a manifest
// in the repo (ServerData/manifest.tsv: name, bytes, sha256, in the server pack's order). The data itself is not in
// the repo: an operator extracts it from their own Server.m2d (`server-data extract`), and the ingest checks every
// file against the manifest, so every ingest reads the same bytes.
//
// MS2_SERVER_DATA=<dir> makes the ingest read the set instead of Server.m2d. The set is packed back into a scratch
// pack (in the server pack's order, names as they were), so the table readers run unchanged and find the same file
// for every name they ask for: the set's files are a subsequence of the server pack, in the same order, so the first
// name match in the set is the first in the pack. The set holds the KMS region files only (table/Server/KR/), so it
// is read on a KR ingest only. Unset, the ingest reads Server.m2d as before.
public static class ServerDataSet {
    public const string Option = "MS2_SERVER_DATA";
    public const string CommandName = "server-data";
    private const string Header = "# name\tbytes\tsha256";

    public readonly record struct Entry(string Name, long Bytes, string Sha256);

    // The manifest that ships with the ingest (copied to the output folder).
    public static string ManifestPath => Path.Combine(AppContext.BaseDirectory, "ServerData", "manifest.tsv");

    // The option's directory, or null when unset or empty. The set is the KMS one: another LOCALE stops the ingest.
    public static string? Dir(string? value, string locale) {
        if (string.IsNullOrWhiteSpace(value)) {
            return null;
        }
        if (locale != "KR") {
            throw new ArgumentException($"{Option} is the KMS server data (LOCALE=KR); LOCALE is {locale}");
        }
        if (!Directory.Exists(value)) {
            throw new DirectoryNotFoundException($"{Option} is set, but there is no directory at path: {value}");
        }
        return value;
    }

    public static IReadOnlyList<Entry> ReadManifest(string path) {
        var entries = new List<Entry>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in System.IO.File.ReadLines(path)) {
            if (line.Length == 0 || line.StartsWith('#')) {
                continue;
            }
            string[] fields = line.Split('\t');
            if (fields.Length != 3 || !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out long bytes)
                || !IsSha256(fields[2])) {
                throw new InvalidDataException($"{path}: not a manifest line (name, bytes, lower-case sha256): {line}");
            }
            CheckName(fields[0]);
            if (!names.Add(fields[0])) {
                throw new InvalidDataException($"{path}: {fields[0]} is listed twice (names are compared without case)");
            }
            entries.Add(new Entry(fields[0], bytes, fields[2]));
        }
        return entries;
    }

    public static string ManifestText(IEnumerable<Entry> entries) {
        var text = new StringBuilder();
        text.Append(Header).Append('\n');
        foreach (Entry entry in entries) {
            text.Append(entry.Name).Append('\t').Append(entry.Bytes.ToString(CultureInfo.InvariantCulture)).Append('\t')
                .Append(entry.Sha256).Append('\n');
        }
        return text.ToString();
    }

    // The manifest entries of the named files, in the pack's order. Every name must be in the pack, as written.
    public static IReadOnlyList<Entry> Describe(M2dReader reader, IEnumerable<string> names) {
        var wanted = new HashSet<string>(names, StringComparer.Ordinal);
        foreach (string name in wanted) {
            CheckName(name);
        }
        var entries = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (PackFileEntry file in reader.Files) {
            if (!wanted.Remove(file.Name)) {
                continue;
            }
            if (!seen.Add(file.Name)) {
                throw new InvalidDataException($"The pack has {file.Name} twice (names are compared without case)");
            }
            byte[] data = reader.GetBytes(file);
            entries.Add(new Entry(file.Name, data.Length, Sha256(data)));
        }
        if (wanted.Count > 0) {
            throw new FileNotFoundException($"The pack has no {string.Join(", ", wanted.Order(StringComparer.Ordinal))}");
        }
        return entries;
    }

    // Writes the manifest's files from the pack into dir. A file already there must be the manifest's; the
    // pack's bytes must be the manifest's too (another pack version stops here). Every file is checked before the
    // first is written, so a pack that is not the manifest's writes nothing; each file is written as name.partial and
    // then renamed, so a stopped run leaves no short file under a manifest name. Returns the files written.
    public static int Extract(M2dReader reader, IReadOnlyList<Entry> manifest, string dir) {
        var files = new Dictionary<string, PackFileEntry>(StringComparer.Ordinal);
        foreach (PackFileEntry file in reader.Files) {
            files.TryAdd(file.Name, file);
        }
        var pending = new List<(string Path, byte[] Data)>();
        foreach (Entry entry in manifest) {
            if (!files.TryGetValue(entry.Name, out PackFileEntry? file)) {
                throw new FileNotFoundException($"The pack has no {entry.Name}");
            }
            byte[] data = reader.GetBytes(file);
            string? problem = Check(data, entry);
            if (problem != null) {
                throw new InvalidDataException($"{entry.Name}: the pack's file is not the manifest's ({problem})");
            }
            string path = FilePath(dir, entry.Name);
            if (System.IO.File.Exists(path)) {
                if (Check(path, entry) != null) {
                    throw new IOException($"{path} is already there and is not the manifest's file; not overwritten");
                }
                continue;
            }
            pending.Add((path, data));
        }
        foreach ((string path, byte[] data) in pending) {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string partial = path + ".partial";
            System.IO.File.WriteAllBytes(partial, data);
            System.IO.File.Move(partial, path);
        }
        return pending.Count;
    }

    // What is wrong with the set in dir: missing, changed and extra files. Empty: the set is the manifest's.
    public static IReadOnlyList<string> Verify(string dir, IReadOnlyList<Entry> manifest) {
        var problems = new List<string>();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (Entry entry in manifest) {
            listed.Add(entry.Name);
            string? problem = Check(FilePath(dir, entry.Name), entry);
            if (problem != null) {
                problems.Add($"{entry.Name}: {problem}");
            }
        }
        foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) {
            string name = Path.GetRelativePath(dir, file).Replace('\\', '/');
            if (!listed.Contains(name)) {
                problems.Add($"{name}: not in the manifest");
            }
        }
        return problems;
    }

    // Checks the set in dir against the manifest and writes it as a pack (outM2d and its .m2h) in the manifest's
    // order. Returns the file count. A pack that fails part way is deleted (outM2d and its .m2h).
    public static int Pack(string dir, IReadOnlyList<Entry> manifest, string outM2d) => Pack(dir, manifest, outM2d, null);

    // afterVerify (tests only) runs with dir between Verify and the packing, so a test can change a file there.
    internal static int Pack(string dir, IReadOnlyList<Entry> manifest, string outM2d, Action<string>? afterVerify) {
        IReadOnlyList<string> problems = Verify(dir, manifest);
        if (problems.Count > 0) {
            throw new InvalidDataException($"{Option}: {dir} is not the manifest's set ({problems.Count} problems): " +
                                           string.Join("; ", problems.Take(10)) + (problems.Count > 10 ? "; ..." : ""));
        }
        afterVerify?.Invoke(dir);
        // Each file is checked again as it is packed, on the bytes that go into the pack: a file changed after Verify
        // stops the ingest too.
        var entries = manifest.ToDictionary(entry => entry.Name, StringComparer.Ordinal);
        try {
            PlayedClientOverlay.CreateInOrder(manifest.Select(entry => new PlayedClientOverlay.NamedFile(entry.Name, FilePath(dir, entry.Name))).ToList(), outM2d,
                file => {
                    byte[] data = System.IO.File.ReadAllBytes(file.Path);
                    string? problem = Check(data, entries[file.Name]);
                    return problem == null ? data : throw new InvalidDataException($"{Option}: {file.Name} changed while it was packed ({problem})");
                });
        } catch {
            System.IO.File.Delete(outM2d);
            System.IO.File.Delete(Path.ChangeExtension(outM2d, ".m2h"));
            throw;
        }
        return manifest.Count;
    }

    // `server-data manifest <Server.m2d> <names file> <manifest out>`: the manifest of the listed files (one name a line).
    // `server-data extract <Server.m2d> <dir> [manifest]`: the manifest's files from the pack into dir.
    // `server-data verify <dir> [manifest]`: the set in dir against the manifest.
    // The manifest defaults to the one that ships with the ingest.
    public static int Run(string[] args, TextWriter output) {
        try {
            switch (args.FirstOrDefault()) {
                case "manifest" when args.Length == 4: {
                    if (System.IO.File.Exists(args[3])) {
                        output.WriteLine($"{args[3]} exists; not overwritten");
                        return 1;
                    }
                    using var reader = new M2dReader(args[1]);
                    string[] names = System.IO.File.ReadLines(args[2]).Where(line => line.Length > 0).ToArray();
                    IReadOnlyList<Entry> entries = Describe(reader, names);
                    System.IO.File.WriteAllText(args[3], ManifestText(entries));
                    output.WriteLine($"{entries.Count} files, {entries.Sum(entry => entry.Bytes)} bytes");
                    return 0;
                }
                case "extract" when args.Length is 3 or 4: {
                    IReadOnlyList<Entry> manifest = ReadManifest(args.Length == 4 ? args[3] : ManifestPath);
                    using var reader = new M2dReader(args[1]);
                    int written = Extract(reader, manifest, args[2]);
                    output.WriteLine($"{written} of {manifest.Count} files written");
                    return 0;
                }
                case "verify" when args.Length is 2 or 3: {
                    IReadOnlyList<Entry> manifest = ReadManifest(args.Length == 3 ? args[2] : ManifestPath);
                    IReadOnlyList<string> problems = Verify(args[1], manifest);
                    foreach (string problem in problems) {
                        output.WriteLine(problem);
                    }
                    output.WriteLine(problems.Count == 0 ? $"{manifest.Count} files, the manifest's set" : $"{problems.Count} problems");
                    return problems.Count == 0 ? 0 : 1;
                }
                default:
                    output.WriteLine($"usage: {CommandName} manifest <Server.m2d> <names file> <manifest out>");
                    output.WriteLine($"       {CommandName} extract <Server.m2d> <dir> [manifest]");
                    output.WriteLine($"       {CommandName} verify <dir> [manifest]");
                    return 2;
            }
        } catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException) {
            output.WriteLine(e.Message);
            return 1;
        }
    }

    private static string? Check(string path, Entry entry) {
        return System.IO.File.Exists(path) ? Check(System.IO.File.ReadAllBytes(path), entry) : "missing";
    }

    private static string? Check(byte[] data, Entry entry) {
        if (data.Length != entry.Bytes) {
            return $"{data.Length} bytes, manifest {entry.Bytes}";
        }
        string sha = Sha256(data);
        return sha == entry.Sha256 ? null : $"sha256 {sha}, manifest {entry.Sha256}";
    }

    // A manifest name is a relative path with / between its parts: not empty, not rooted, no backslash, and no empty,
    // . or .. part, so it names a file inside the set's directory.
    private static void CheckName(string name) {
        if (name.Length == 0 || name.StartsWith('/') || name.Contains('\\') || Path.IsPathRooted(name)
            || name.Split('/').Any(part => part is "" or "." or "..")) {
            throw new InvalidDataException($"'{name}' is not a server data file name (a relative path with / between its parts)");
        }
    }

    // The file's path in dir. A name outside dir (CheckName lets none through) stops here too.
    private static string FilePath(string dir, string name) {
        CheckName(name);
        string root = Path.GetFullPath(dir);
        string path = Path.GetFullPath(Path.Combine(root, name.Replace('/', Path.DirectorySeparatorChar)));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.Ordinal)) {
            throw new InvalidDataException($"'{name}' is outside {dir}");
        }
        return path;
    }

    private static bool IsSha256(string text) => text.Length == 64 && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Sha256(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
