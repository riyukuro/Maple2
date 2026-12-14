using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace Maple2.File.Ingest.Helpers;

/// <summary>
/// The sequences and text keys of an npc model read the way the client loads them, for models that anikeytext.xml has no
/// row for. The client gets a sequence's keys from the kf it loads for the kfm (CKfmModel registers a callback per text
/// key of each NiSequenceData's GetTextKeys(), kfmmodel.cpp:381-400; AnimationCallbackManager does the same,
/// animationcallbackmanager.cpp:140-170). Those keys are the kf's own NiTextKeyExtraData ("start", "end", ...) followed by
/// the rows of the companion xml &lt;kf folder&gt;&lt;kfm name&gt;.xml under the element named as the kf file
/// (NiTextKeyExtraData::LoadBinary joins the two lists unsorted; the client's xml reader takes the first element of the
/// name and its &lt;key text time&gt; rows, skipping keys without text). anikeytext.xml lists the same keys in the same
/// order, each time written with six decimals.
/// </summary>
public static class KfmTextKeys {
    public record Sequence(int Id, string KfPath, string Name);

    public record Model(string Nif, IReadOnlyList<Sequence> Sequences);

    /// <summary>A kf sequence: its name and text keys, in file order.</summary>
    public record KfSequence(string Name, IReadOnlyList<(string Text, float Time)> Keys);

    private const string KfmMagic = ";Gamebryo KFM File Version 30.2.0.3b\n";

    /// <summary>
    /// A binary KFM 30.2.0.3b: its nif and its sequences (id, kf path, name; the name is empty when the kfm leaves it to
    /// the kf). Transitions are read past. Null when the bytes are not such a KFM.
    /// </summary>
    public static Model? ReadKfm(byte[] data) {
        if (data.Length < KfmMagic.Length || Encoding.Latin1.GetString(data, 0, KfmMagic.Length) != KfmMagic) {
            return null;
        }
        try {
            int at = KfmMagic.Length + 1; // endian byte
            string nif = Str(data, ref at);
            _ = Str(data, ref at); // root
            at += 16; // default sync and non-sync types, then their durations
            uint count = U32(data, ref at);
            var sequences = new List<Sequence>((int) Math.Min(count, 1024));
            for (uint i = 0; i < count; i++) {
                int id = (int) U32(data, ref at);
                string kf = Str(data, ref at);
                string name = Str(data, ref at);
                uint transitions = U32(data, ref at);
                for (uint t = 0; t < transitions; t++) {
                    at += 4; // destination id
                    uint type = U32(data, ref at);
                    if (type is 4 or 5) {
                        continue; // DEFAULT_SYNC, DEFAULT_NONSYNC: no data of their own
                    }
                    at += 4; // duration
                    uint pairs = U32(data, ref at);
                    for (uint p = 0; p < pairs; p++) {
                        _ = Str(data, ref at);
                        _ = Str(data, ref at);
                    }
                    uint chain = U32(data, ref at);
                    at += (int) (8 * chain); // sequence id, duration
                }
                sequences.Add(new Sequence(id, kf, name));
            }
            return new Model(nif, sequences);
        } catch (ArgumentOutOfRangeException) {
            return null;
        }
    }

    /// <summary>
    /// The NiSequenceData blocks of a kf, each with the keys of its NiTextKeyExtraData. Null when the file is not a
    /// Gamebryo file this reader takes (it needs the block sizes of 20.2.0.7 and later).
    /// </summary>
    public static List<KfSequence>? ReadKf(byte[] data) {
        try {
            int nl = Array.IndexOf(data, (byte) '\n');
            if (nl < 0) {
                return null;
            }
            int at = nl + 1;
            uint version = U32(data, ref at);
            if (version < 0x14020007) {
                return null;
            }
            at += 1 + 4; // endian, user version
            int blockCount = (int) U32(data, ref at);
            at += 4 + (int) BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at)); // metadata
            int typeCount = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at));
            at += 2;
            var types = new string[typeCount];
            for (int i = 0; i < typeCount; i++) {
                string type = Str(data, ref at);
                int cut = type.IndexOf('\x01');
                types[i] = cut < 0 ? type : type[..cut];
            }
            var blockType = new string[blockCount];
            for (int i = 0; i < blockCount; i++) {
                blockType[i] = types[BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(at)) & 0x7fff];
                at += 2;
            }
            var blockStart = new int[blockCount];
            int sizes = at;
            at += 4 * blockCount;
            int stringCount = (int) U32(data, ref at);
            at += 4; // max string length
            var strings = new string[stringCount];
            for (int i = 0; i < stringCount; i++) {
                strings[i] = Str(data, ref at);
            }
            int groups = (int) U32(data, ref at);
            at += 4 * groups;
            for (int i = 0; i < blockCount; i++) {
                blockStart[i] = at;
                at += (int) BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(sizes + 4 * i));
            }

            string? StringAt(uint index) => index < strings.Length ? strings[index] : null;

            var result = new List<KfSequence>();
            for (int i = 0; i < blockCount; i++) {
                if (blockType[i] != "NiSequenceData") {
                    continue;
                }
                // NiSequenceData (20.5.0.2+): Name, Num Evaluators, Evaluators, Text Keys, ...
                int o = blockStart[i];
                string name = StringAt(U32(data, ref o)) ?? "";
                uint evaluators = U32(data, ref o);
                o += (int) (4 * evaluators);
                int textKeys = (int) U32(data, ref o);
                var keys = new List<(string, float)>();
                if (textKeys >= 0 && textKeys < blockCount && blockType[textKeys] == "NiTextKeyExtraData") {
                    // NiTextKeyExtraData: Name, Num Text Keys, then (Time, Value) per key
                    int k = blockStart[textKeys] + 4;
                    uint keyCount = U32(data, ref k);
                    for (uint n = 0; n < keyCount; n++) {
                        float time = BinaryPrimitives.ReadSingleLittleEndian(data.AsSpan(k));
                        k += 4;
                        string? text = StringAt(U32(data, ref k));
                        if (text != null) {
                            keys.Add((text, time));
                        }
                    }
                }
                result.Add(new KfSequence(name, keys));
            }
            return result;
        } catch (ArgumentOutOfRangeException) {
            return null;
        } catch (IndexOutOfRangeException) {
            return null;
        }
    }

    /// <summary>
    /// The sequence a kfm row loads from its kf: the one of the row's name (exact, then without case), else the first
    /// (NiActorManager::AddSequenceData / NiSequenceData::CreateSequenceDataFromFile; a row without a name loads the
    /// kf's first object, its first sequence).
    /// </summary>
    public static KfSequence? Pick(IReadOnlyList<KfSequence> sequences, string name) {
        if (sequences.Count == 0) {
            return null;
        }
        if (name.Length > 0) {
            foreach (KfSequence sequence in sequences) {
                if (sequence.Name == name) {
                    return sequence;
                }
            }
            foreach (KfSequence sequence in sequences) {
                if (sequence.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) {
                    return sequence;
                }
            }
        }
        return sequences[0];
    }

    /// <summary>
    /// The companion xml's keys by kf name: under the &lt;ms2&gt; root, the first element of each name (by case) and its
    /// &lt;key text time&gt; rows; keys without text are left out. Times as the client reads them, (float) atof.
    /// </summary>
    public static Dictionary<string, List<(string Text, float Time)>> ReadCompanionXml(byte[] data) {
        var map = new Dictionary<string, List<(string, float)>>(StringComparer.Ordinal);
        XDocument doc;
        try {
            // parsed from text: most of these files declare euc-kr, which XDocument.Load cannot open without the code
            // page provider (their keys are ascii)
            doc = XDocument.Parse(Decode(data));
        } catch (System.Xml.XmlException) {
            return map;
        }
        if (doc.Root is not { Name.LocalName: "ms2" } root) {
            return map;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (XElement element in root.Elements()) {
            if (!seen.Add(element.Name.LocalName)) {
                continue;
            }
            var keys = new List<(string, float)>();
            foreach (XElement key in element.Elements("key")) {
                string? text = (string?) key.Attribute("text");
                if (string.IsNullOrEmpty(text)) {
                    continue;
                }
                double.TryParse((string?) key.Attribute("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out double time);
                keys.Add((text, (float) time));
            }
            map[element.Name.LocalName] = keys;
        }
        return map;
    }

    /// <summary>
    /// A file a kfm names, relative to the kfm's folder, as a pack entry: "." is skipped, ".." is the parent folder,
    /// lower case like the pack's entry names.
    /// </summary>
    public static string Resolve(string kfmEntry, string named) {
        string folder = kfmEntry.Replace('\\', '/');
        int slash = folder.LastIndexOf('/');
        var parts = new List<string>(slash < 0 ? [] : folder[..slash].Split('/', StringSplitOptions.RemoveEmptyEntries));
        foreach (string part in named.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)) {
            if (part == ".") {
                continue;
            }
            if (part == "..") {
                if (parts.Count > 0) {
                    parts.RemoveAt(parts.Count - 1);
                }
                continue;
            }
            parts.Add(part);
        }
        return string.Join('/', parts).ToLowerInvariant();
    }

    /// <summary>A key time as anikeytext.xml writes it (six decimals) and the ingest reads it back.</summary>
    public static float AsWritten(float time) {
        return (float) double.Parse(((double) time).ToString("F6", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    // utf-8 (with or without its mark) or utf-16 by mark; bytes that are not utf-8 are euc-kr (code page 949)
    private static string Decode(byte[] data) {
        if (data.Length >= 2 && (data[0], data[1]) is (0xFF, 0xFE) or (0xFE, 0xFF)) {
            return (data[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(data, 2, data.Length - 2);
        }
        int start = data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF ? 3 : 0;
        try {
            return new UTF8Encoding(false, true).GetString(data, start, data.Length - start);
        } catch (DecoderFallbackException) {
            return CodePagesEncodingProvider.Instance.GetEncoding(949)!.GetString(data, start, data.Length - start);
        }
    }

    private static uint U32(byte[] data, ref int at) {
        uint value = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(at, 4));
        at += 4;
        return value;
    }

    private static string Str(byte[] data, ref int at) {
        int length = (int) U32(data, ref at);
        string value = Encoding.Latin1.GetString(data.AsSpan(at, length));
        at += length;
        return value;
    }
}
