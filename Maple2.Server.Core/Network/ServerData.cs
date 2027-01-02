using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Maple2.Server.Core.Constants;
using Maple2.Tools;

namespace Maple2.Server.Core.Network;

// The data pack this server offers its players (extension bit ServerData; the MS2Godot client's docs/server-data.md): a folder
// its author's tool has built, with list.json and the files that list names by hash. DATA_PACK names the folder. Its list is read once,
// at the start, so every connection is offered the pack the server started with until it is restarted, also when the folder
// gets a new build in between. The hash, the size, the name and whether players need it are the pack's own.
public sealed class ServerData {
    public const string Folder = "DATA_PACK";
    public const string Url = "DATA_PACK_URL";
    public const string OnWeb = "DATA_PACK_WEB";

    // Where the web server serves the pack (DATA_PACK_WEB=true), below its own address.
    public const string WebPath = "server-data";
    public const string ListName = "list.json";

    public const int HashSize = 32;
    // What the client reads at most.
    private const int MaxList = 8 << 20, MaxName = 100, MaxAddress = 500, MaxFiles = 20_000, MaxFile = 64 << 20;
    private const long MaxAll = 1L << 30;
    // And of whole archives (the list's "archives").
    private const int MaxArchives = 1000, MaxIndex = 32 << 20;
    private const long MaxData = 16L << 30, MaxArchivesAll = 64L << 30;

    // The pack of this process, null for none. Set at the start only.
    public static ServerData? Current { get; internal set; }

    // The SHA-256 of the list as it is in the folder: what client and server call the pack by.
    public byte[] Hash { get; private init; } = [];
    public string Name { get; private init; } = "";
    public string Address { get; private init; } = "";
    public bool Needed { get; private init; }
    // Of all files and whole archives, each counted once.
    public long Size { get; private init; }

    // For the web server: the list's bytes, and the files it names with their sizes.
    public byte[] List { get; private init; } = [];
    public bool Served { get; private init; }
    private readonly Dictionary<string, long> files;
    private readonly string folder;

    public bool Is(byte[]? hash) => hash != null && Hash.AsSpan().SequenceEqual(hash);

    // The path of a file the list names and its size; null for any other name, so no name from outside gets into a path.
    public (string Path, long Size)? File(string? hash) =>
        hash != null && files.TryGetValue(hash, out long size) ? (Path.Combine(folder, "files", hash), size) : null;

    // Reads the pack the settings name into Current. One line for the console when it can not be offered: the server then does
    // not start, rather than let players in who were meant to have it.
    public static string? Problem() {
        Current = Read(Environment.GetEnvironmentVariable(Folder), Environment.GetEnvironmentVariable(Url),
            Environment.GetEnvironmentVariable(OnWeb), Target.WebUri, ClientVersion.IsGms2, out string? problem);
        return problem;
    }

    public static ServerData? Read(string? folder, string? url, string? onWeb, Uri web, bool gms2, out string? problem) {
        problem = null;
        folder = folder?.Trim() ?? "";
        url = url?.Trim() ?? "";
        if (folder.Length == 0) {
            return null;
        }
        bool served = false;
        if (!string.IsNullOrWhiteSpace(onWeb) && !bool.TryParse(onWeb, out served)) {
            problem = $"{OnWeb} '{onWeb}' is not true or false";
            return null;
        }
        if (url.Length == 0 && !served) {
            problem = $"{Folder} is set, but not where players load it: set {Url} to the address of that folder, or {OnWeb}=true to let this server's web server give it out";
            return null;
        }
        string address = url.Length > 0 ? url : new Uri(web, WebPath).AbsoluteUri;
        if (address.Length > MaxAddress || !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0) {
            problem = $"{Url} '{address}' is no http or https address the client takes (at most {MaxAddress} characters, no name, password, ? or #)";
            return null;
        }

        string path = Path.Combine(folder, ListName);
        try {
            if (new FileInfo(path).Length > MaxList) {
                throw new FormatException($"more than {MaxList} bytes");
            }
            byte[] list = System.IO.File.ReadAllBytes(path);
            int mark = list.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8.Preamble.Length : 0;
            using JsonDocument document = JsonDocument.Parse(list.AsMemory(mark), new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = document.RootElement;
            if (root.GetProperty("format").GetInt64() != 1) {
                throw new FormatException("its format is not 1");
            }
            string name = root.GetProperty("name").GetString() ?? "";
            if (string.IsNullOrWhiteSpace(name) || name.Length > MaxName || !Shows(name)) {
                throw new FormatException($"its name is empty, longer than {MaxName} characters or has characters that do not show");
            }
            (string Region, long Version) wanted = gms2 ? ("GMS2", ClientVersion.GMS2) : ("KMS", ClientVersion.KMS2);
            JsonElement data = root.GetProperty("base");
            string? region = data.GetProperty("region").GetString();
            long version = data.GetProperty("version").GetInt64();
            if (region != wanted.Region || version != wanted.Version) {
                throw new FormatException($"it is made for {region} {version}, this server's clients are {wanted.Region} {wanted.Version}");
            }

            var files = new Dictionary<string, long>(StringComparer.Ordinal);
            JsonElement rows = root.GetProperty("files");
            if (rows.GetArrayLength() > MaxFiles) {
                throw new FormatException($"it has {rows.GetArrayLength()} files, the client takes at most {MaxFiles}");
            }
            long all = 0; // as the client counts, a file named twice counts twice
            foreach (JsonElement file in rows.EnumerateArray()) {
                Add(file, MaxFile, MaxAll);
            }
            if (root.TryGetProperty("archives", out JsonElement archives)) {
                if (archives.GetArrayLength() > MaxArchives) {
                    throw new FormatException($"it has {archives.GetArrayLength()} whole archives, the client takes at most {MaxArchives}");
                }
                all = 0;
                foreach (JsonElement archive in archives.EnumerateArray()) {
                    if (archive.TryGetProperty("file", out JsonElement loose)) {
                        Add(loose, MaxData, MaxArchivesAll);
                        continue;
                    }
                    Add(archive.GetProperty("data"), MaxData, MaxArchivesAll);
                    Add(archive.GetProperty("index"), MaxIndex, MaxArchivesAll);
                }
            }

            void Add(JsonElement file, long most, long mostInAll) {
                string hash = file.GetProperty("sha256").GetString() ?? "";
                long size = file.GetProperty("size").GetInt64();
                if (hash.Length != HashSize * 2 || !hash.All(char.IsAsciiHexDigitLower) || size < 1 || files.GetValueOrDefault(hash, size) != size) {
                    throw new FormatException($"file {hash} of {size} bytes: no hash in small letters, no size, or the same file with two sizes");
                }
                if (size > most || (all += size) > mostInAll) {
                    throw new FormatException($"file {hash} of {size} bytes: the client takes at most {most} bytes a file and {mostInAll} in all");
                }
                files[hash] = size;
                if (served && (new FileInfo(Path.Combine(folder, "files", hash)) is var there) && (!there.Exists || there.Length != size)) {
                    throw new FormatException($"files/{hash} is missing or has not its {size} bytes");
                }
            }

            return new ServerData(folder, files) {
                Hash = SHA256.HashData(list),
                Name = name,
                Address = address,
                Needed = root.GetProperty("needed").GetBoolean(),
                Size = files.Values.Sum(),
                List = list,
                Served = served,
            };
        } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException or InvalidOperationException
            or KeyNotFoundException or OverflowException or ArgumentException) {
            problem = $"{Folder}: {path} is no list of a built pack: {ex.Message}";
            return null;
        }
    }

    private ServerData(string folder, Dictionary<string, long> files) {
        this.folder = folder;
        this.files = files;
    }

    /// <summary>The client refuses a text of the server owner (this name, a restart's reason) with characters that hide, break the line
    /// or turn the writing direction.</summary>
    public static bool Shows(string text) => !text.EnumerateRunes().Any(rune => rune.Value == 0xFFFD || Rune.GetUnicodeCategory(rune)
        is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator
        or UnicodeCategory.Surrogate or UnicodeCategory.PrivateUse or UnicodeCategory.OtherNotAssigned);
}
