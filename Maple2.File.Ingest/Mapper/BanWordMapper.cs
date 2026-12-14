using System.Xml.Serialization;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Xml.String;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Mapper;

// The client's word tables (string/<language>/<table>.xml). Each table keeps its kind: the client matches a banword
// inside a text and a banwordall word only as a whole word, so merging them into one list refused "title" for "tit".
// The tables of every language are read: the server cannot tell which language a client reads.
public class BanWordMapper : TypeMapper<BanWordMetadata> {
    private static readonly Dictionary<string, BanWordKind> Tables = new() {
        ["banword"] = BanWordKind.BanWord,
        ["banwordall"] = BanWordKind.BanWordAll,
        ["ugcbanword"] = BanWordKind.Ugc,
        ["startwithword"] = BanWordKind.StartWith,
        ["reserveword"] = BanWordKind.ReserveWord,
        ["reserveidall"] = BanWordKind.ReserveIdAll,
        ["reserveidany"] = BanWordKind.ReserveIdAny,
    };

    private readonly M2dReader xmlReader;

    public BanWordMapper(M2dReader xmlReader) {
        this.xmlReader = xmlReader;
    }

    protected override IEnumerable<BanWordMetadata> Map() {
        var serializer = new XmlSerializer(typeof(StringMapping));
        var seen = new HashSet<(BanWordKind, string)>();
        foreach (PackFileEntry entry in xmlReader.Files.OrderBy(file => file.Name, StringComparer.Ordinal)) {
            if (!TableKind(entry.Name, out BanWordKind kind)) {
                continue;
            }
            if (serializer.Deserialize(xmlReader.GetXmlReader(entry)) is not StringMapping mapping) {
                continue;
            }
            foreach (Key key in mapping.key) {
                if (Word(key.name) is { } word && seen.Add((kind, word.ToLowerInvariant()))) {
                    yield return new BanWordMetadata(0, word, kind);
                }
            }
        }
    }

    // string/<language>/<table>.xml (or <language>/<table>.xml in the data pack).
    public static bool TableKind(string entryName, out BanWordKind kind) {
        string[] parts = entryName.Replace('\\', '/').Split('/');
        kind = default;
        if (parts.Length < 2 || !parts[^1].EndsWith(".xml", StringComparison.OrdinalIgnoreCase)
            || (parts.Length > 2 && !parts[^3].Equals("string", StringComparison.OrdinalIgnoreCase))) {
            return false;
        }
        return Tables.TryGetValue(Path.GetFileNameWithoutExtension(parts[^1]).ToLowerInvariant(), out kind);
    }

    // CBanTextChecker::LoadWords: an entry is "word" or "word,replacement" and the word is kept; more parts are not an
    // entry the client reads.
    public static string? Word(string? entry) {
        if (string.IsNullOrEmpty(entry)) {
            return null;
        }
        string[] parts = entry.Split(',', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length is 1 or 2 ? parts[0] : null;
    }
}
