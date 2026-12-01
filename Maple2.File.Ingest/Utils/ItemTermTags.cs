using System.Xml;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;

namespace Maple2.File.Ingest.Utils;

// The TermTag term an item lasts to: its life termTag, a term's name (ItemPeriod::Load, commonfiles/itemdatastruct.cpp:811),
// which the parser's ItemData does not read. The data pack's item files are read raw for it, each by the environment
// the client selects (PlayedNpcStats.SelectEnvironment); the played client's itemdata rows give it from their selected
// environment.
public static class ItemTermTags {
    public static string Read(XmlElement? environment) => environment?["life"]?.GetAttribute("termTag") ?? string.Empty;

    // The pack's items of a term, by id. Only files that name a termTag are parsed.
    public static Dictionary<int, string> Pack(M2dReader reader, Func<XmlElement, bool> available) {
        var tags = new Dictionary<int, string>();
        foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("item/", StringComparison.OrdinalIgnoreCase))) {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id)
                || !reader.GetString(file).Contains("termTag", StringComparison.Ordinal)
                || reader.GetXmlDocument(file).DocumentElement is not { } root) {
                continue;
            }
            string tag = Read(PlayedNpcStats.SelectEnvironment(root, available,
                feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));
            if (tag.Length > 0) {
                tags[id] = tag;
            }
        }
        return tags;
    }
}
