using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.IO.Crypto.Stream;
using Microsoft.Win32.SafeHandles;

namespace Maple2.File.Ingest.Helpers;

// What each table of the ingest was made from: the files of the packs its mapper read, seen at the read itself, so no
// list of them has to be kept by hand. A later import of some tables only (--only) compares them with the packs of then
// and knows every table that would come out another way.
//
// The files are kept in groups ("buckets"): a file of table/, string/ or of a small folder is one of its own, the files
// of a big folder (item/, npc/, ...) are one together. A bucket's digest is over the names, the sizes and the
// stored bytes of its files, in the pack's order.
public sealed class PackReads : IDisposable {
    // A folder of a pack with more files than this is one bucket, unless each mapper reads a few single files of it.
    public const int SmallFolder = 100;
    private static readonly string[] SingleFiles = ["table", "string"];
    // The key column of the checksum table takes 255 characters, and the table's own name goes in front.
    private const int LongestKey = 150;
    private const string NamesOnly = "#names";

    // What is read while it is the current one: a table's mapper, or a value several of them share.
    public sealed class Scope {
        private readonly ConcurrentDictionary<string, byte> buckets = new();
        private readonly ConcurrentDictionary<DateTime, byte> times = new();

        public IEnumerable<string> Buckets => buckets.Keys.Order(StringComparer.Ordinal);
        public IEnumerable<DateTime> Times => times.Keys;

        internal void Add(string bucket) => buckets.TryAdd(bucket, 0);
        internal void Add(DateTime time) => times.TryAdd(time, 0);

        internal void Add(Scope other) {
            foreach (string bucket in other.buckets.Keys) {
                Add(bucket);
            }
            foreach (DateTime time in other.times.Keys) {
                Add(time);
            }
        }
    }

    private sealed class Pack(string label, string path) : IDisposable {
        public readonly string Label = label;
        public readonly Dictionary<string, List<(string Name, IPackFileHeader Header)>> Buckets = new();
        public readonly HashSet<string> BigFolders = [];
        public readonly Dictionary<string, List<string>> SmallFolders = new();
        public readonly SafeFileHandle File = System.IO.File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        public uint Names;

        public void Dispose() => File.Dispose();
    }

    private static readonly AsyncLocal<Scope?> Current = new();
    private static readonly ConditionalWeakTable<M2dReader, Pack> Watched = new();
    private static readonly ConditionalWeakTable<object, ConcurrentDictionary<object, Lazy<(object? Value, Scope Scope)>>> Kept = new();

    private readonly Dictionary<string, Pack> packs = new();
    private readonly Dictionary<string, string> folders = new();
    private readonly ConcurrentDictionary<string, uint?> digests = new();

    // The reads outside every scope: the features, the locale's folders. They decide over all tables.
    public Scope Loose { get; } = new();

    public IEnumerable<(string Label, uint Names)> Packs => packs.Values.Select(pack => (pack.Label, pack.Names));

    // Notes every read of the pack from here on. A model pack's files are grouped by their extension.
    public void Watch(M2dReader reader, string label, string path, bool byExtension = false) {
        if (Watched.TryGetValue(reader, out _)) {
            return; // the played client's pack is the data folder's own
        }
        var pack = new Pack(label, path);
        HashSet<string> big = byExtension ? [] : reader.Files.GroupBy(file => TopFolder(file.Name))
            .Where(folder => folder.Key.Length > 0 && folder.Count() > SmallFolder && !SingleFiles.Contains(folder.Key)).Select(folder => folder.Key).ToHashSet();
        pack.BigFolders.UnionWith(big);
        var names = new StringBuilder();
        foreach (PackFileEntry file in reader.Files) {
            string name = file.Name.ToLowerInvariant();
            string folder = TopFolder(name);
            string group = byExtension ? System.IO.Path.GetExtension(name) : big.Contains(folder) ? folder : name;
            string bucket = Key(label, group);
            if (!pack.Buckets.TryGetValue(bucket, out List<(string, IPackFileHeader)>? files)) {
                pack.Buckets.Add(bucket, files = []);
                names.Append(group).Append('\n');
                if (!byExtension && !big.Contains(folder)) {
                    if (!pack.SmallFolders.TryGetValue(folder, out List<string>? singles)) {
                        pack.SmallFolders.Add(folder, singles = []);
                    }
                    singles.Add(bucket);
                }
            }
            files.Add((file.Name, file.FileHeader));
            file.FileHeader = new Recorder(file.FileHeader, bucket, this);
        }
        pack.Names = Crc(Encoding.UTF8.GetBytes(names.ToString()));
        packs.Add(label, pack);
        Watched.Add(reader, pack);
    }

    // A folder of loose files, one bucket (NoteFolder).
    public void WatchFolder(string label, string path) => folders[label] = path;

    // Runs the action and gives what it read.
    public static Scope In(Action action) {
        Scope? outer = Current.Value;
        var scope = new Scope();
        Current.Value = scope;
        try {
            action();
        } finally {
            Current.Value = outer;
        }
        return scope;
    }

    // A value read once per owner and key, whose reads count for everyone that takes it.
    public static T Once<T>(object owner, object key, Func<T> read) {
        (object? value, Scope scope) = Kept.GetOrCreateValue(owner).GetOrAdd(key, _ => new Lazy<(object?, Scope)>(() => {
            object? result = null;
            Scope own = In(() => result = read());
            return (result, own);
        })).Value;
        Current.Value?.Add(scope);
        return (T) value!;
    }

    // For a use the packs' reads do not show: all files of a folder, also those read before by another table's mapper.
    public static void Note(M2dReader? reader, string folder) => Note(reader, folder, string.Empty);

    // For a use of the files' names alone (is there such a file?).
    public static void NoteNames(M2dReader? reader, string folder) => Note(reader, folder, NamesOnly);

    private static void Note(M2dReader? reader, string folder, string suffix) {
        if (reader == null || Current.Value is not { } scope || !Watched.TryGetValue(reader, out Pack? pack)) {
            return;
        }
        if (pack.BigFolders.Contains(folder)) {
            scope.Add(Key(pack.Label, folder) + suffix);
        } else if (suffix.Length == 0) {
            foreach (string bucket in pack.SmallFolders.GetValueOrDefault(folder, [])) {
                scope.Add(bucket);
            }
        }
        // The names of a small folder's files are in the pack's Names, which decides over all tables.
    }

    public static void NoteFolder(string label) => Current.Value?.Add(label + ":");

    // A point in time the rows depend on: they come out another way from then on.
    public static void NoteTime(DateTime time) => Current.Value?.Add(time);

    // The digest of a bucket as the packs are now; null when there is no such bucket any more.
    public uint? Digest(string bucket) => digests.GetOrAdd(bucket, Compute);

    private uint? Compute(string bucket) {
        string label = bucket[..bucket.IndexOf(':')];
        if (folders.TryGetValue(label, out string? folder)) {
            return FolderDigest(folder);
        }
        if (!packs.TryGetValue(label, out Pack? pack)) {
            return null;
        }
        bool namesOnly = bucket.EndsWith(NamesOnly, StringComparison.Ordinal);
        if (!pack.Buckets.TryGetValue(namesOnly ? bucket[..^NamesOnly.Length] : bucket, out List<(string Name, IPackFileHeader Header)>? files)) {
            return null;
        }
        var bytes = new uint[files.Count];
        if (!namesOnly) {
            Parallel.For(0, files.Count, () => Array.Empty<byte>(), (i, _, buffer) => {
                IPackFileHeader header = files[i].Header;
                int size = (int) header.EncodedFileSize;
                if (buffer.Length < size) {
                    buffer = new byte[Math.Max(size, 1 << 16)];
                }
                Span<byte> stored = buffer.AsSpan(0, size);
                for (int read = 0; read < size;) {
                    int count = RandomAccess.Read(pack.File, stored[read..], (long) header.Offset + read);
                    if (count == 0) {
                        throw new EndOfStreamException($"The {pack.Label} pack ends inside {files[i].Name}");
                    }
                    read += count;
                }
                bytes[i] = Crc(stored);
                return buffer;
            }, _ => { });
        }
        var all = new StringBuilder();
        for (int i = 0; i < files.Count; i++) {
            (string name, IPackFileHeader header) = files[i];
            all.Append(name).Append('\t');
            if (!namesOnly) {
                all.Append($"{header.FileSize}\t{header.CompressedFileSize}\t{(uint) header.BufferFlag}\t{bytes[i]}");
            }
            all.Append('\n');
        }
        return Crc(Encoding.UTF8.GetBytes(all.ToString()));
    }

    private static uint FolderDigest(string folder) {
        var all = new StringBuilder();
        foreach (string file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)) {
            all.Append($"{System.IO.Path.GetRelativePath(folder, file)}\t{Crc(System.IO.File.ReadAllBytes(file))}\n");
        }
        return Crc(Encoding.UTF8.GetBytes(all.ToString()));
    }

    public static uint Crc(string text) => Crc(Encoding.UTF8.GetBytes(text));

    public static uint Crc(ReadOnlySpan<byte> data) {
        uint crc = ~0u;
        foreach (ulong word in MemoryMarshal.Cast<byte, ulong>(data[..(data.Length & ~7)])) {
            crc = BitOperations.Crc32C(crc, word);
        }
        foreach (byte value in data[(data.Length & ~7)..]) {
            crc = BitOperations.Crc32C(crc, value);
        }
        return ~crc;
    }

    private static string TopFolder(string name) {
        int slash = name.IndexOf('/');
        return slash < 0 ? string.Empty : name[..slash].ToLowerInvariant();
    }

    // The key column ignores case and accents, so a name with other letters than ASCII goes in as its hash.
    private static string Key(string label, string group) =>
        $"{label}:{(group.Length <= LongestKey && Ascii.IsValid(group) ? group : $"~{Crc(group):x8}{Crc(group + "~"):x8}")}";

    public void Dispose() {
        foreach (Pack pack in packs.Values) {
            pack.Dispose();
        }
    }

    // Stands for a file's header in its pack. Every read of the file starts with its offset.
    private sealed class Recorder(IPackFileHeader header, string bucket, PackReads owner) : IPackFileHeader {
        public ulong Offset {
            get {
                (Current.Value ?? owner.Loose).Add(bucket);
                return header.Offset;
            }
            set => header.Offset = value;
        }

        public PackVersion Version => header.Version;
        public Encryption BufferFlag { get => header.BufferFlag; set => header.BufferFlag = value; }
        public int FileIndex { get => header.FileIndex; set => header.FileIndex = value; }
        public uint EncodedFileSize { get => header.EncodedFileSize; set => header.EncodedFileSize = value; }
        public ulong CompressedFileSize { get => header.CompressedFileSize; set => header.CompressedFileSize = value; }
        public ulong FileSize { get => header.FileSize; set => header.FileSize = value; }
        public void Encode(BinaryWriter writer) => header.Encode(writer);
    }
}
