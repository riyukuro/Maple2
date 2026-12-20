using System.Xml.Linq;
using System.Xml.Serialization;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Table;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.File.Ingest.Helpers;

// Client tables Ms2.Formats.Tables has no reader for yet, read as the client's loaders read them from the file
// ClientTableFiles.Root picks (the played client's copy, else the data pack's) with ClientTableFiles.RowPick's row
// test. Each reader keeps what its loader keeps: the rows it skips are skipped, and a later row of an id replaces an
// earlier one (the loaders' CAtlMap::SetAt). Attribute values read as XmlGetAttr reads them (tinyxmlhelper.cpp):
// sscanf "%d" for 32-bit values (a leading number, the old value kept when there is none), _atoi64 for 64-bit ones.
public static class ClientTableRows {
    public const string ItemExtractionFile = "itemextraction.xml";
    public const string UgcDesignFile = "ugcdesign.xml";
    public const string InstrumentFile = "instrumentinfo.xml";
    public const string InstrumentCategoryFile = "instrumentcategoryinfo.xml";
    public const string MasteryRecipeFile = "masteryreceipe.xml";

    // TryCount is the server's: the client's loader does not read it (the tooltip's try count is the item's own
    // extraction count, astooltip.cpp:3597), and the server makes an item with it (its glamour forge count).
    public sealed record Extraction(int TargetItemId, int TryCount, int ScrollCount, int ResultItemId);

    // CItemExtractionTable::Load (itemextractiontable.cpp:55): every <key> row (no locale or feature test), keyed by
    // TargetItemID; a row whose ScrollCount (unsigned) is below 1 is skipped. skipped counts those rows.
    public static Dictionary<int, Extraction> ItemExtraction(XElement? root, out int skipped) {
        skipped = 0;
        var results = new Dictionary<int, Extraction>();
        if (root == null) {
            return results;
        }
        foreach (XElement row in root.Elements("key")) {
            int scrollCount = Int(row, "ScrollCount"), target = Int(row, "TargetItemID"), result = Int(row, "ResultItemID");
            if ((uint) scrollCount < 1) {
                skipped++;
                continue;
            }
            results[target] = new Extraction(target, Int(row, "TryCount"), scrollCount, result);
        }
        return results;
    }

    // PriceType is the file's value; CUGCDesignData::Parse converts it (ConvertPriceType, ugccubecategorytable.cpp:445:
    // 1 merets, 2 red merets, 3 red merets else merets, any other meso), as the server's currency type reads it.
    // MarketMaxPrice is the file's value: 0 there stands for the constant UGCShopSellMaxPrice (Parse), which the
    // server's price range already takes for 0 (UgcMarketRules.PriceRange).
    // Visible is the row's "visible" (0 when it has none, the CUGCDesignData constructor's value): the design window
    // lists only visible rows (UIUGCItemEditDialog, uiugcitemeditdialog.cpp:1234), so an item of a hidden row is
    // never offered as a new design.
    public sealed record UgcDesign(int ItemId, int ItemGrade, int PriceType, long Price, long SalePrice, long MarketMinPrice, long MarketMaxPrice,
        bool Visible);

    // CUGCDesignTable::Reload (ugcdesigntable.cpp, 0x14089e630) and CUGCDesignData::Parse (0x14089e270): the
    // available <list> rows (IsElementAvailable; its IsLocaleInList test passes every row that one keeps), keyed by
    // itemID, a row of itemID 0 skipped.
    public static Dictionary<int, UgcDesign> UgcDesigns(XElement? root, ClientTables.RowPick pick) {
        var results = new Dictionary<int, UgcDesign>();
        if (root == null) {
            return results;
        }
        foreach (XElement row in root.Elements("list").Where(pick.Available)) {
            int itemId = Int(row, "itemID");
            if (itemId == 0) {
                continue;
            }
            results[itemId] = new UgcDesign(itemId, Int(row, "itemGrade"), Int(row, "priceType"), Long(row, "price"),
                Long(row, "salePrice"), Long(row, "marketMinPrice"), Long(row, "marketMaxPrice"), Int(row, "visible") != 0);
        }
        return results;
    }

    // The design window charges the sale price (UIUGCItemEditDialog::GetDesignPrice, 0x141b43240, with the event rate
    // on it); the blueprint dialog charges the blueprint row's price (UIItemBlueprintCreateDialog, the fee of
    // 35200000's m_nPrice).
    public static long CreatePrice(UgcDesign design, int blueprintId) {
        return design.ItemId == blueprintId ? design.Price : design.SalePrice;
    }

    public sealed record Instrument(int Id, int Category, int EquipItemId, int SoloRelayScoreCount);

    // LoadInstruments (unit_14072bdc0_instrumenttable.cpp, 0x14072c6c0): the available <instrument> rows by id.
    public static Dictionary<int, Instrument> Instruments(XElement? root, ClientTables.RowPick pick) {
        var results = new Dictionary<int, Instrument>();
        if (root == null) {
            return results;
        }
        foreach (XElement row in root.Elements("instrument").Where(pick.Available)) {
            int id = Int(row, "id");
            results[id] = new Instrument(id, Int(row, "category"), Int(row, "equipItemId"), Int(row, "soloRelayScoreCount"));
        }
        return results;
    }

    public sealed record InstrumentCategory(int Id, int GMId, int PercussionId);

    // LoadCategories (0x14072c920): the available <category> rows by id.
    public static Dictionary<int, InstrumentCategory> InstrumentCategories(XElement? root, ClientTables.RowPick pick) {
        var results = new Dictionary<int, InstrumentCategory>();
        if (root == null) {
            return results;
        }
        foreach (XElement row in root.Elements("category").Where(pick.Available)) {
            int id = Int(row, "id");
            results[id] = new InstrumentCategory(id, Int(row, "GMId"), Int(row, "percussionId"));
        }
        return results;
    }

    // Every instrument row with its category's MIDI program and percussion: LoadInstruments keeps a row whose
    // category has no row, and that one plays with 0 for both. noCategory counts them.
    public static Dictionary<int, InstrumentMetadata> InstrumentEntries(IReadOnlyDictionary<int, Instrument> instruments,
            IReadOnlyDictionary<int, InstrumentCategory> categories, out int noCategory) {
        var results = new Dictionary<int, InstrumentMetadata>();
        noCategory = 0;
        foreach ((int id, Instrument info) in instruments) {
            if (!categories.TryGetValue(info.Category, out InstrumentCategory? category)) {
                noCategory++;
            }
            results[id] = new InstrumentMetadata(
                Id: id,
                EquipId: info.EquipItemId,
                ScoreCount: info.SoloRelayScoreCount,
                Category: info.Category,
                MidiId: category?.GMId ?? 0,
                PercussionId: category?.PercussionId ?? 0);
        }
        return results;
    }

    // CMasteryTable::LoadReceipes (masterytable.cpp:226): the available <receipe> rows by id (CMasteryReceipe::Load
    // keeps every row), read with the parser's row type after its clean-up (Sanitizer.RemoveEmpty, as
    // ParseMasteryRecipe) so the values read as the server reads them.
    public static List<MasteryRecipe> MasteryRecipes(XElement? root, ClientTables.RowPick pick) {
        if (root == null) {
            return [];
        }
        var kept = new Dictionary<int, XElement>();
        foreach (XElement row in root.Elements("receipe").Where(pick.Available)) {
            kept[Int(row, "id")] = row;
        }
        // The rows go to the parser without their locale and feature: its root filters on them again (with the
        // ingest's locale, not the pick's), and these are the rows already picked.
        var document = new XElement("ms2", kept.Values.Select(row => {
            var copy = new XElement(row);
            copy.Attribute("locale")?.Remove();
            copy.Attribute("feature")?.Remove();
            return copy;
        }));
        using var reader = new StringReader(Sanitizer.RemoveEmpty(document.ToString()));
        var parsed = (MasteryRecipeRoot) new XmlSerializer(typeof(MasteryRecipeRoot)).Deserialize(reader)!;
        return parsed.receipe.ToList();
    }

    // How the client's rows differ from the data pack's (both read to the server's entries): ids only the client
    // keeps (added), ids both keep (kept; changed when a field differs, counted per field) and ids only the pack keeps
    // (dropped: the client has no row for them).
    public sealed record Diff(int Rows, int Added, int Kept, int Changed, int Dropped, IReadOnlyList<(string Field, int Rows)> Fields,
            IReadOnlyList<int> AddedIds, IReadOnlyList<int> DroppedIds) {
        public string Line(string table) {
            string fields = string.Join(", ", Fields.Select(field => $"{field.Field} {field.Rows}"));
            return $"{table}: {Rows} rows from the client's table: {Added} added, {Kept} kept ({Changed} changed; by field: {fields}), "
                   + $"{Dropped} only in the data pack dropped (first ids added: {string.Join(", ", AddedIds.Take(8))}; "
                   + $"dropped: {string.Join(", ", DroppedIds.Take(8))})";
        }
    }

    public static Diff Compare<T>(IReadOnlyDictionary<int, T> client, IReadOnlyDictionary<int, T> pack, params (string Name, Func<T, object?> Value)[] fields) {
        int kept = 0, changed = 0;
        var byField = new int[fields.Length];
        foreach ((int id, T row) in client) {
            if (!pack.TryGetValue(id, out T? packRow)) {
                continue;
            }
            kept++;
            bool differs = false;
            for (int i = 0; i < fields.Length; i++) {
                if (!Equals(fields[i].Value(row), fields[i].Value(packRow))) {
                    byField[i]++;
                    differs = true;
                }
            }
            if (differs) changed++;
        }
        List<int> added = client.Keys.Where(id => !pack.ContainsKey(id)).Order().ToList();
        List<int> dropped = pack.Keys.Where(id => !client.ContainsKey(id)).Order().ToList();
        return new Diff(client.Count, added.Count, kept, changed, dropped.Count,
            fields.Select((field, i) => (field.Name, byField[i])).ToList(), added, dropped);
    }

    private static int Int(XElement row, string name) {
        string? text = (string?) row.Attribute(name);
        return ScanInt(text, out int value) ? value : 0;
    }

    // sscanf "%d": the leading number after white space and a sign; false when there is none.
    private static bool ScanInt(string? text, out int value) {
        value = 0;
        if (text == null) {
            return false;
        }
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        bool negative = false;
        if (i < text.Length && (text[i] == '-' || text[i] == '+')) negative = text[i++] == '-';
        int start = i;
        long result = 0;
        for (; i < text.Length && text[i] >= '0' && text[i] <= '9'; i++) result = unchecked(result * 10 + (text[i] - '0'));
        if (i == start) {
            return false;
        }
        value = unchecked((int) (negative ? -result : result));
        return true;
    }

    // _atoi64: the leading number, 0 without one.
    private static long Long(XElement row, string name) {
        string? text = (string?) row.Attribute(name);
        if (text == null) {
            return 0;
        }
        int i = 0;
        while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
        bool negative = false;
        if (i < text.Length && (text[i] == '-' || text[i] == '+')) negative = text[i++] == '-';
        long result = 0;
        for (; i < text.Length && text[i] >= '0' && text[i] <= '9'; i++) result = unchecked(result * 10 + (text[i] - '0'));
        return negative ? -result : result;
    }
}
