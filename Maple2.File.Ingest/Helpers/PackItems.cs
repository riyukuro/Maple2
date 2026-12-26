using System.Xml;
using Maple2.File.IO.Crypto.Common;

namespace Maple2.File.Ingest.Helpers;

// What the data pack's own item files (item/x/yy/<id>.xml) say where the parser's defaults hide it.
public static class PackItems {
    public static Dictionary<int, PackFileEntry> Files(IEnumerable<PackFileEntry> files) {
        var items = new Dictionary<int, PackFileEntry>();
        foreach (PackFileEntry file in files) {
            if (file.Name.StartsWith("item/") && int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id)) {
                items[id] = file;
            }
        }
        return items;
    }

    // Whether no available environment of the item names a rank. The client's rank is then 0, none
    // (CItemData, commonfiles/itemdata.cpp): a copy has the rarity its packet names, and a shop counts copies of any
    // rarity as its price.
    public static bool HasNoRank(XmlDocument file, Func<XmlElement, bool> available) {
        foreach (XmlNode node in file.SelectNodes("ms2/environment")!) {
            if (node is XmlElement environment && available(environment) && environment["property"]?.HasAttribute("rank") == true) {
                return false;
            }
        }
        return true;
    }
}
