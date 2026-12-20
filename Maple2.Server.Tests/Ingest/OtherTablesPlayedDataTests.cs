using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Each of these tables holds the played client's rows, as its loader keeps them (ClientTableRows), and no row of an id
// only the data folder's pack lists:
//   itemextraction.xml          CItemExtractionTable::Load (itemextractiontable.cpp:55): every row with a scroll count
//   ugcdesign.xml               CUGCDesignTable::Reload (0x14089e630): available rows with an item
//   instrumentinfo.xml          LoadInstruments (0x14072c6c0) with LoadCategories (0x14072c920): available rows
//   masteryreceipe.xml          CMasteryTable::LoadReceipes (masterytable.cpp:226): available rows
// A later row of an id replaces an earlier one in each. The rows are read here with XmlDocument and the ingest's locale
// and feature test, apart from the readers under test. Needs MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML
// (PlayedClientData): Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class OtherTablesPlayedDataTests {
    private sealed record Data(string Locale, ItemExtractionTable Extraction, UgcDesignTable Design, InstrumentTable Instrument,
        MasteryRecipeTable Recipe, M2dReader Played);
    private static Data? data;
    private static PlayedClientData? opened;

    [OneTimeSetUp]
    public void Load() {
        if (data != null) {
            return;
        }
        opened = PlayedClientData.Open();
        var mapper = new TableMapper(opened.Xml, "en", opened.Played, null, opened.Locale);
        T Parse<T>(string name) => (T) typeof(TableMapper).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
        data = new Data(opened.Locale, Parse<ItemExtractionTable>("ParseItemExtraction"), Parse<UgcDesignTable>("ParseUgcDesignTable"),
            Parse<InstrumentTable>("ParseInstrument"), Parse<MasteryRecipeTable>("ParseMasteryRecipe"), opened.Played);
    }

    [OneTimeTearDown]
    public void Close() {
        opened?.Dispose();
        opened = null;
        data = null;
    }

    // The played client's rows of a table by id, the last of an id kept; available ones only unless all.
    private static Dictionary<int, XmlElement> Rows(string file, string row, string key, bool all = false) {
        XmlDocument? document = ClientListedRows.PlayedTable(data!.Played, data.Locale, file);
        Assert.That(document, Is.Not.Null, $"the played client has no {file}");
        var rows = new Dictionary<int, XmlElement>();
        foreach (XmlElement node in document!.DocumentElement!.ChildNodes.OfType<XmlElement>().Where(node => node.Name == row)) {
            if (all || FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))) {
                rows[Int(node, key)] = node;
            }
        }
        return rows;
    }

    private static int Int(XmlElement node, string name) => int.TryParse(node.GetAttribute(name), out int value) ? value : 0;
    private static long Long(XmlElement node, string name) => long.TryParse(node.GetAttribute(name), out long value) ? value : 0;

    private static void Check(string table, int rows, int ingested, List<string> wrong) {
        TestContext.Out.WriteLine($"{data!.Locale}: {table}: {rows} played client rows, {ingested} ingested");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(30)));
            Assert.That(ingested, Is.EqualTo(rows), $"{table}: an ingested row the played client has none for");
        });
    }

    [Test]
    public void Extraction_HoldsThePlayedClientsRows() {
        Dictionary<int, XmlElement> rows = Rows("itemextraction.xml", "key", "TargetItemID", all: true);
        var wrong = new List<string>();
        int kept = 0;
        foreach ((int id, XmlElement row) in rows) {
            if (Int(row, "ScrollCount") < 1) {
                if (data!.Extraction.Entries.ContainsKey(id)) wrong.Add($"{id}: no scroll count, ingested");
                continue;
            }
            kept++;
            if (!data!.Extraction.Entries.TryGetValue(id, out ItemExtractionTable.Entry? entry)) {
                wrong.Add($"{id} missing");
            } else if ((entry.TryCount, entry.ScrollCount, entry.ResultItemId) != (Int(row, "TryCount"), Int(row, "ScrollCount"), Int(row, "ResultItemID"))) {
                wrong.Add($"{id}: {entry}");
            }
        }
        Check("itemextraction", kept, data!.Extraction.Entries.Count, wrong);
        if (data.Locale == "KR") {
            // 11200072 only the played client lists; 11200056 only the pack.
            Assert.That(data.Extraction.Entries.ContainsKey(11200072) && !data.Extraction.Entries.ContainsKey(11200056), Is.True);
        }
    }

    [Test]
    public void Design_HoldsThePlayedClientsRows() {
        Dictionary<int, XmlElement> rows = Rows("ugcdesign.xml", "list", "itemID");
        rows.Remove(0);
        var wrong = new List<string>();
        foreach ((int id, XmlElement row) in rows) {
            if (!data!.Design.Entries.TryGetValue(id, out UgcDesignTable.Entry? entry)) {
                wrong.Add($"{id} missing");
                continue;
            }
            long price = id == Constant.BlueprintId ? Long(row, "price") : Long(row, "salePrice");
            if ((entry.ItemRarity, (int) entry.CurrencyType, entry.CreatePrice, entry.MarketMinPrice, entry.MarketMaxPrice, entry.Visible)
                != (Int(row, "itemGrade"), Int(row, "priceType"), price, Long(row, "marketMinPrice"), Long(row, "marketMaxPrice"),
                    Int(row, "visible") != 0)) {
                wrong.Add($"{id}: {entry}");
            }
        }
        Check("ugcdesign", rows.Count, data!.Design.Entries.Count, wrong);
        if (data.Locale == "KR") {
            // The pack charges 50 for 50400228 and lists 11401077 the client does not.
            Assert.That((data.Design.Entries[50400228].CreatePrice, data.Design.Entries.ContainsKey(11401077)), Is.EqualTo((100L, false)));
            // The two hidden rows: the design window does not list them, the blueprint dialog prices from 35200000.
            Assert.That(data.Design.Entries.Where(entry => !entry.Value.Visible).Select(entry => entry.Key).Order(),
                Is.EqualTo(new[] { 13000070, 35200000 }));
        }
    }

    [Test]
    public void Instrument_HoldsThePlayedClientsRows() {
        Dictionary<int, XmlElement> categories = Rows("instrumentcategoryinfo.xml", "category", "id");
        Dictionary<int, XmlElement> rows = Rows("instrumentinfo.xml", "instrument", "id");
        var wrong = new List<string>();
        // Every available row, as LoadInstruments keeps it: one whose category has no row plays with 0 for both.
        foreach ((int id, XmlElement row) in rows) {
            categories.TryGetValue(Int(row, "category"), out XmlElement? category);
            if (!data!.Instrument.Entries.TryGetValue(id, out InstrumentMetadata? entry)) {
                wrong.Add($"{id} missing");
            } else if (entry != new InstrumentMetadata(id, Int(row, "equipItemId"), Int(row, "soloRelayScoreCount"), Int(row, "category"),
                           category == null ? 0 : Int(category, "GMId"), category == null ? 0 : Int(category, "percussionId"))) {
                wrong.Add($"{id}: {entry}");
            }
        }
        Check("instrumentinfo", rows.Count, data!.Instrument.Entries.Count, wrong);
        if (data.Locale == "KR") {
            // 97 (category 35) only the played client lists; 83 (category 31, JPInstrument) only the pack.
            Assert.That(data.Instrument.Entries.ContainsKey(97) && !data.Instrument.Entries.ContainsKey(83), Is.True);
        }
    }

    [Test]
    public void Recipe_HoldsThePlayedClientsRows() {
        Dictionary<int, XmlElement> rows = Rows("masteryreceipe.xml", "receipe", "id");
        var wrong = new List<string>();
        foreach ((int id, XmlElement row) in rows) {
            if (!data!.Recipe.Entries.TryGetValue(id, out MasteryRecipeTable.Entry? entry)) {
                wrong.Add($"{id} missing");
                continue;
            }
            if (Recipe(entry) != Recipe(id, row)) {
                wrong.Add($"{id}: {Recipe(entry)} against the client's {Recipe(id, row)}");
            }
        }
        Check("masteryreceipe", rows.Count, data!.Recipe.Entries.Count, wrong);
        if (data.Locale == "KR") {
            // A smithing row with four materials, two of them by tag, a meso cost and a reward item.
            Assert.That(Recipe(data.Recipe.Entries[70000055]), Does.Contain("33000075:None:1:13,30000447:None:4:50,40100002:RedCrystal:3:20,40100003:BlueCrystal:3:20"));
            MasteryRecipeTable.Entry farming = data.Recipe.Entries[50000001];
            // The pack's row gives 8 and 10; 70000050 only the played client lists, 70000012 only the pack.
            Assert.That((farming.HighRateLimitCount, farming.NormalRateLimitCount, data.Recipe.Entries.ContainsKey(70000050),
                data.Recipe.Entries.ContainsKey(70000012)), Is.EqualTo((10, 13, true, false)));
        }
    }

    // Every field of a recipe entry, and the same read from the client's row: requireItem1-5 and rewardItem1-5 are
    // "id[:tag],rarity,amount" (an empty one or id 0 is no item; a rarity or amount that does not read is 1),
    // requireQuest and habitatMapId lists, requireLevel 50 for pet taming (CMasteryReceipe::Load).
    private static string Recipe(MasteryRecipeTable.Entry entry) =>
        string.Join(" | ", (int) entry.Type, entry.NoRewardExp, entry.RequiredMastery, entry.RequiredMeso, string.Join(",", entry.RequiredQuests),
            entry.RequiredLevel, entry.RewardExp, entry.RewardMastery, entry.HighRateLimitCount, entry.NormalRateLimitCount,
            Items(entry.RequiredItems), string.Join(",", entry.HabitatMapId), Items(entry.RewardItems));

    private static string Recipe(int id, XmlElement row) {
        int type = Int(row, "masteryType");
        return string.Join(" | ", type, Int(row, "exceptRewardExp") != 0, Int(row, "requireMastery"), Long(row, "requireMeso"),
            string.Join(",", Ints(row, "requireQuest")), (MasteryType) type == MasteryType.PetTaming ? 50 : Int(row, "requireLevel"),
            Long(row, "rewardExp"), Int(row, "rewardMastery"), Int(row, "highPropLimitCount"), Int(row, "normalPropLimitCount"),
            RowItems(row, "requireItem"), string.Join(",", Ints(row, "habitatMapId")), RowItems(row, "rewardItem"));
    }

    private static string Items(IEnumerable<ItemComponent> items) =>
        string.Join(",", items.Select(item => $"{item.ItemId}:{item.Tag}:{item.Rarity}:{item.Amount}"));

    private static string RowItems(XmlElement row, string prefix) {
        var items = new List<string>();
        for (int i = 1; i <= 5; i++) {
            string[] parts = row.GetAttribute($"{prefix}{i}").Split(',');
            if (parts[0].Length == 0 || parts[0] == "0") {
                continue;
            }
            string[] idTag = parts[0].Split(':');
            string tag = idTag.Length > 1 && idTag[1].Trim().Length > 0 ? idTag[1] : "None";
            int rarity = parts.Length > 1 && short.TryParse(parts[1], out short r) ? r : 1;
            int amount = parts.Length > 2 && int.TryParse(parts[2], out int a) ? a : 1;
            items.Add($"{int.Parse(idTag[0])}:{tag}:{rarity}:{amount}");
        }
        return string.Join(",", items);
    }

    private static IEnumerable<int> Ints(XmlElement row, string name) =>
        row.GetAttribute(name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse);
}
