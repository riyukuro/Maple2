using System.Runtime.CompilerServices;
using System.Xml;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// The set item table as the played client reads it (SetItemTable::LoadSets, setitemtable.cpp:105, from
// Table/SetItemInfo.xml): the available <set> rows, one per id (FUN_14028faa0), each a SetItemInfo (SetItemInfo::Load,
// setiteminfo.cpp:40) with its id, item ids (itemIDs) and the available <part>s inside the row
// (SetItemOptionPart::Load, setitemoptionpart.cpp:33). The client has no table/setitemoption.xml and reads no optionID:
// a set without <part>s gives no bonus. A part holds the stats of DAT_1439f48d0 and the special abilities of
// DAT_1439f4910 by their option names (table/statstringtable.xml and table/specialabilitystringtable.xml, the names
// GetStatName and FUN_14081d380 give), each an int that a valueType 2 name keeps in thousandths (BaseOption::GetRate);
// other attributes of a part (car on 17110837 and 18011804) are not read. LoadSets stops at the first bad row (a set id
// of 0 or one already read, a part count below 1 or one already read, unequal additionalEffectID and
// additionalEffectLevel lists) and keeps the sets read before it.
public static class ClientSetItems {
    public const string TableName = "setiteminfo.xml";
    private const string StatTable = "statstringtable.xml";

    // The stat ids SetItemOptionPart::Load reads (DAT_1439f48d0): str dex int luk hp asp msp atp evp cap ndd pap map par mar pen.
    public static readonly int[] StatKeys = [0, 1, 2, 3, 4, 13, 14, 15, 16, 17, 20, 23, 24, 25, 26, 31];
    // The special ability ids it reads (DAT_1439f4910): finalAdditionalDamage sgi_elite sgi_boss lddincrease.
    public static readonly int[] SpecialKeys = [7, 11, 12, 25];

    // What a read kept, for the ingest's log. Unread: the part attributes the client does not read, by name.
    public sealed record Counts(int Sets, int SetsWithParts, int Parts, int Stats, int Specials, int Effects, int Unmapped,
        IReadOnlyDictionary<string, int> Unread, string? StoppedAt);

    // The reads of each played pack, by language, locale and feature levels (the row pick's; the levels are replaced,
    // not changed in place, so the dictionary itself is the key): TableMapper and ItemMapper take the one table.
    private static readonly ConditionalWeakTable<M2dReader, Dictionary<(string, string, object), (SetItemTable?, Counts?)>> Reads = new();

    // The played client's table, null without a played client or without its set, stat or special ability table (the
    // data pack's table is then read as before). Read once per played pack, language, locale and feature levels.
    public static SetItemTable? Read(M2dReader? played, string language, out Counts? counts) {
        counts = null;
        if (played == null) {
            return null;
        }
        Dictionary<(string, string, object), (SetItemTable?, Counts?)> reads = Reads.GetOrCreateValue(played);
        (string, string, object) key = (language, FeatureLocaleFilter.Locale, FeatureLocaleFilter.Features);
        lock (reads) {
            if (!reads.TryGetValue(key, out (SetItemTable? Table, Counts? Counts) read)) {
                read.Table = ReadPlayed(played, language, out read.Counts);
                reads[key] = read;
            }
            counts = read.Counts;
            return read.Table;
        }
    }

    private static SetItemTable? ReadPlayed(M2dReader played, string language, out Counts? counts) {
        counts = null;
        XElement? root = ClientTableFiles.Root(played, null, TableName);
        XmlDocument? stats = ClientListedRows.PlayedTable(played, FeatureLocaleFilter.Locale, StatTable);
        XmlDocument? specials = ClientListedRows.PlayedTable(played, FeatureLocaleFilter.Locale, "specialabilitystringtable.xml");
        if (root == null || stats == null || specials == null) {
            return null;
        }
        Dictionary<int, string> names = SetNames(played, language);
        return Read(root, ClientTableFiles.RowPick(), stats, specials, names, out counts);
    }

    // The table of a SetItemInfo.xml root, with the client's row pick, stat and special ability tables, and set names.
    public static SetItemTable Read(XElement root, ClientTables.RowPick pick, XmlDocument statTable, XmlDocument specialTable,
                                    IReadOnlyDictionary<int, string> names, out Counts counts) {
        Dictionary<int, string> statNames = OptionNames(statTable);
        Dictionary<int, string> specialNames = OptionNames(specialTable);
        var statTypes = new ClientSpecialAbility(statTable);
        var specialTypes = new ClientSpecialAbility(specialTable);
        HashSet<string> read = new(StringComparer.Ordinal) { "count", "additionalEffectID", "additionalEffectLevel", "animationPrefix", "setEffect", "groundAttribute" };
        foreach (int key in StatKeys) {
            if (statNames.TryGetValue(key, out string? name)) read.Add(name);
        }
        foreach (int key in SpecialKeys) {
            if (specialNames.TryGetValue(key, out string? name)) read.Add(name);
        }

        var results = new Dictionary<int, SetItemTable.Entry>();
        var unread = new SortedDictionary<string, int>(StringComparer.Ordinal);
        int withParts = 0, partCount = 0, statCount = 0, specialCount = 0, effectCount = 0;
        string? stopped = null;
        foreach (XElement row in pick.Collect(root, "set", "id")) {
            int id = Int(row, "id");
            var parts = new SortedDictionary<int, SetBonusMetadata>();
            foreach (XElement part in row.Elements("part")) {
                if (!pick.Available(part)) {
                    continue;
                }
                int count = Int(part, "count");
                List<int> effectIds = Tokens(part, "additionalEffectID");
                List<int> effectLevels = Tokens(part, "additionalEffectLevel");
                if (count < 1 || parts.ContainsKey(count) || effectIds.Count != effectLevels.Count) {
                    stopped = $"set {id} part count {count}";
                    break;
                }
                var bonus = new ClientSpecialAbility.Stats();
                foreach (int key in StatKeys) {
                    int value = statNames.TryGetValue(key, out string? name) ? Int(part, name) : 0;
                    if (value != 0) {
                        statCount++;
                        statTypes.Add(bonus, name!, value);
                    }
                }
                foreach (int key in SpecialKeys) {
                    int value = specialNames.TryGetValue(key, out string? name) ? Int(part, name) : 0;
                    if (value != 0) {
                        specialCount++;
                        specialTypes.Add(bonus, name!, value);
                    }
                }
                foreach (XAttribute attribute in part.Attributes()) {
                    if (!read.Contains(attribute.Name.LocalName)) {
                        unread[attribute.Name.LocalName] = unread.GetValueOrDefault(attribute.Name.LocalName) + 1;
                    }
                }
                effectCount += effectIds.Count;
                parts[count] = new SetBonusMetadata(
                    Count: count,
                    AdditionalEffects: effectIds.Zip(effectLevels, (effect, level) => new SetBonusAdditionalEffect(effect, (short) level)).ToArray(),
                    Values: bonus.Values,
                    Rates: bonus.Rates,
                    SpecialValues: bonus.SpecialValues,
                    SpecialRates: bonus.SpecialRates);
            }
            if (stopped == null && (id == 0 || results.ContainsKey(id))) {
                stopped = $"set {id}";
            }
            if (stopped != null) {
                break;
            }
            if (parts.Count > 0) withParts++;
            partCount += parts.Count;
            // optionID: the data pack's link to its table/setitemoption.xml; neither the client nor the server reads it.
            results[id] = new SetItemTable.Entry(
                Info: new SetItemInfoMetadata(id, names.GetValueOrDefault(id, string.Empty), Tokens(row, "itemIDs").ToArray(), Int(row, "optionID")),
                Options: parts.Values.ToArray());
        }
        int unmapped = statTypes.Unmapped.Values.Sum() + specialTypes.Unmapped.Values.Sum();
        counts = new Counts(results.Count, withParts, partCount, statCount, specialCount, effectCount, unmapped, unread, stopped);
        return new SetItemTable(results);
    }

    // The set ids that list each item, in file order (the client's m_byItem multimap).
    public static Dictionary<int, List<int>> ByItem(SetItemTable table) {
        var byItem = new Dictionary<int, List<int>>();
        foreach (SetItemTable.Entry entry in table.Entries.Values) {
            foreach (int itemId in entry.Info.ItemIds) {
                if (!byItem.TryGetValue(itemId, out List<int>? sets)) {
                    byItem[itemId] = sets = [];
                }
                sets.Add(entry.Info.Id);
            }
        }
        return byItem;
    }

    // option by key id of a string table (statstringtable, specialabilitystringtable).
    private static Dictionary<int, string> OptionNames(XmlDocument table) {
        var names = new Dictionary<int, string>();
        foreach (XmlElement row in table.SelectNodes("ms2/key")!.OfType<XmlElement>()) {
            if (int.TryParse(row.GetAttribute("id"), out int id) && row.GetAttribute("option") is { Length: > 0 } option) {
                names.TryAdd(id, option);
            }
        }
        return names;
    }

    // The set names of the played client's string folder (string/<folder>/setitemname.xml, PackTables.PlayedStringFolder,
    // as the item names), then the ids that folder lacks from its LOCALE folder (string/<locale>/setitemname.xml): a pack
    // with several region folders names from the ingest's language folder, which lacks the sets only the played client
    // has (21042701). The server shows no set name; the name is the metadata's.
    private static Dictionary<int, string> SetNames(M2dReader played, string language) {
        const string file = "setitemname.xml";
        var names = new Dictionary<int, string>();
        foreach (string folder in new[] { PackTables.PlayedStringFolder(PackTables.PlayedNames(played), language, file), FeatureLocaleFilter.Locale.ToLowerInvariant() }) {
            string path = $"string/{folder}/{file}";
            Maple2.File.IO.Crypto.Common.PackFileEntry? entry = played.Files.FirstOrDefault(entry => entry.Name.Equals(path, StringComparison.OrdinalIgnoreCase));
            if (entry == null) {
                continue;
            }
            foreach (XmlElement row in played.GetXmlDocument(entry).SelectNodes("ms2/key")!.OfType<XmlElement>()) {
                if (int.TryParse(row.GetAttribute("id"), out int id)) {
                    names.TryAdd(id, row.GetAttribute("name"));
                }
            }
        }
        return names;
    }

    // XmlGetAttr into an int: 0 without the attribute or with another text.
    private static int Int(XElement element, string name) => int.TryParse((string?) element.Attribute(name), out int value) ? value : 0;

    // XmlTokenList: the comma separated numbers.
    private static List<int> Tokens(XElement element, string name) {
        var values = new List<int>();
        foreach (string token in ((string?) element.Attribute(name) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
            if (int.TryParse(token, out int value)) values.Add(value);
        }
        return values;
    }
}
