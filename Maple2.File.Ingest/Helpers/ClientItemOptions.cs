using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// The option fields the client reads of each item (ItemMetadataClientOption), from its item data: the <environment>
// the client keeps (PlayedNpcStats.SelectEnvironment, as CItemDataTable::LoadItemDataFile selects it), the first item
// of an id kept (itemdatatable.cpp:743). <option constantID randomID optionLevel optionLevelFactor> (CItemData,
// commonfiles/itemdatastruct.cpp); a file that names them constant and random is read by those names. The equip
// subtype is <property subtype> of a type 1 item, else 0 (CItemData::GetEquipSubtype, itemdata.cpp:509); a pet is a
// type 11 item (CItemData::IsPetItem). An item without a constantID or randomID is left out.
public static class ClientItemOptions {
    // The client's item option tables (ClientItemOptionTable), read by the client's own readers from the played client's
    // tables first, then the data pack's; the option names are mapped by the client's stat and special ability string
    // tables. A value whose name is neither a stat nor a special ability is left out: ApplyConstantOptions and the random
    // option loader skip it.
    public static ClientItemOptionTable Table(M2dReader? playedReader, M2dReader xmlReader) {
        ClientTables.RowPick pick = ClientTableFiles.RowPick();
        string[] stats = ClientTables.OptionNameTable.Read(
            ClientTableFiles.Root(playedReader, xmlReader, "statstringtable.xml"), ClientTables.OptionNameTable.StatCount);
        string[] specials = ClientTables.OptionNameTable.Read(
            ClientTableFiles.Root(playedReader, xmlReader, "specialabilitystringtable.xml"), ClientTables.OptionNameTable.SpecialCount);
        (int Stat, int Special) Lookup(string name) {
            int stat = ClientTables.OptionNameTable.Find(stats, name);
            if (stat != -1) return (stat, 0);
            return (-1, Math.Max(ClientTables.OptionNameTable.Find(specials, name), 0));
        }

        var constants = new Dictionary<int, ClientItemOptionTable.ConstantRank[]>();
        foreach ((int code, List<ClientTables.ItemOptionConstantTable.Rank> ranks) in ClientTables.ItemOptionConstantTable.Read(
                     ClientTableFiles.Root(playedReader, xmlReader, "itemoptionconstant.xml"), pick)) {
            constants[code] = ranks.Select(rank => new ClientItemOptionTable.ConstantRank(rank.Grade, rank.Formula,
                rank.Values.Select(value => (value, id: Lookup(value.Name)))
                    .Where(entry => entry.id.Stat != -1 || entry.id.Special != 0)
                    .Select(entry => new ClientItemOptionTable.ConstantValue(entry.value.Name, entry.id.Stat, entry.id.Special,
                        entry.value.Amount, entry.value.LuaIndex))
                    .ToArray())).ToArray();
        }

        var randoms = new Dictionary<int, ClientItemOptionTable.RandomOption>();
        foreach ((int code, ClientTables.ItemOptionRandomTable.Row row) in ClientTables.ItemOptionRandomTable.Read(
                     ClientTableFiles.Root(playedReader, xmlReader, "itemoptionrandom.xml"), pick)) {
            randoms[code] = new ClientItemOptionTable.RandomOption(row.PickCount, row.RarePickOne, row.StatGroup,
                row.Values.Select(value => (value, id: Lookup(value.Name)))
                    .Where(entry => entry.id.Stat != -1 || entry.id.Special != 0)
                    .Select(entry => new ClientItemOptionTable.RandomValue(entry.value.Name, entry.id.Stat, entry.id.Special,
                        entry.value.StatId, entry.value.Weight))
                    .ToArray());
        }

        var variations = new Dictionary<int, ClientItemOptionTable.Variation>();
        foreach ((int id, ClientTables.ItemOptionVariationTable.Row row) in ClientTables.ItemOptionVariationTable.Read(
                     ClientTableFiles.Root(playedReader, xmlReader, "itemoptionvariation.xml"))) {
            variations[id] = new ClientItemOptionTable.Variation(row.HighStat,
                row.Values.Select(value => new ClientItemOptionTable.VariationValue(value.Stat, value.Weight)).ToArray());
        }

        Console.WriteLine($"{Maple2.Model.Common.TableNames.CLIENT_ITEM_OPTION}: {constants.Count} constant codes, {randoms.Count} random codes, {variations.Count} variations");
        return new ClientItemOptionTable(constants, randoms, variations);
    }

    public static Dictionary<int, ItemMetadataClientOption> Read(M2dReader reader, Func<XmlElement, bool> available) {
        var result = new Dictionary<int, ItemMetadataClientOption>();
        var seen = new HashSet<int>();
        foreach (var file in reader.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
            XmlNodeList? items = reader.GetXmlDocument(file).DocumentElement?.SelectNodes("item");
            if (items == null) {
                continue;
            }
            foreach (XmlElement item in items.OfType<XmlElement>()) {
                if (!int.TryParse(item.GetAttribute("id"), out int id) || id == 0 || !seen.Add(id)) {
                    continue;
                }
                XmlElement? environment = PlayedNpcStats.SelectEnvironment(item, available,
                    feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
                if (Of(environment) is { } option) {
                    result[id] = option;
                }
            }
        }
        return result;
    }

    public static ItemMetadataClientOption? Of(XmlElement? environment) {
        XmlElement? option = environment?["option"];
        if (option == null) {
            return null;
        }
        int constantId = Int(option, option.HasAttribute("constantID") ? "constantID" : "constant", 0);
        int randomId = Int(option, option.HasAttribute("randomID") ? "randomID" : "random", 0);
        if (constantId == 0 && randomId == 0) {
            return null;
        }
        XmlElement? property = environment!["property"];
        int type = property == null ? 0 : Int(property, "type", 0);
        return new ItemMetadataClientOption(
            ConstantId: constantId,
            RandomId: randomId,
            OptionLevel: Int(option, "optionLevel", 1),
            OptionLevelFactor: Int(option, "optionLevelFactor", 0),
            EquipSubtype: type == 1 && property != null ? Int(property, "subtype", 0) : 0,
            Pet: type == 11);
    }

    private static int Int(XmlElement element, string name, int fallback) {
        return element.HasAttribute(name) && int.TryParse(element.GetAttribute(name), out int value) ? value : fallback;
    }
}
