using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Table cites: each table the ingest takes from the played client (ClientTablesIngestTests) holds the played client's
// rows, field by field, as its loader keeps them:
//   gacha_info.xml              ItemGachaBoxTable::Load (0x14059dea0, itemgachaboxtable.cpp:82): one row per randomBoxID
//   itemexchangescrolltable.xml CItemExchangeScrollTable::Load (0x1405951f0, itemexchangescrolltable.cpp:88): a later row
//                               of an id replaces the earlier one
//   itemenchanttransform.xml    CItemEnchantTransformTable::LoadItemEnchantTransform (0x140591630,
//                               itemenchanttransformtable.cpp:97): every row in file order
// The rows are read here with XmlDocument and the ingest's locale and feature test, apart from the reader under test.
// Needs MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML (PlayedClientData): Assert.Ignore without them, so CI runs none of it.
[NonParallelizable]
public class ClientTablesPlayedDataTests {
    private sealed record Data(string Locale, GachaInfoTable Gacha, ItemExchangeScrollTable Exchange, ItemEnchantTransformTable Enchant,
        List<XmlElement> GachaRows, List<XmlElement> ExchangeRows, List<XmlElement> EnchantRows);
    private static Data? data;

    [OneTimeSetUp]
    public void Load() {
        if (data != null) {
            return;
        }
        using PlayedClientData opened = PlayedClientData.Open();
        var mapper = new TableMapper(opened.Xml, "en", opened.Played, null, opened.Locale);
        T Parse<T>(string name) => (T) typeof(TableMapper).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
        string locale = opened.Locale;
        M2dReader played = opened.Played;
        data = new Data(locale, Parse<GachaInfoTable>("ParseGachaInfoTable"), Parse<ItemExchangeScrollTable>("ParseItemExchangeScrollTable"),
            Parse<ItemEnchantTransformTable>("ParseItemEnchantTransform"), Rows(played, locale, "gacha_info.xml", "randomBox"),
            Rows(played, locale, "itemexchangescrolltable.xml", "exchange"), Rows(played, locale, "itemenchanttransform.xml", "transform"));
    }

    // The played client's available rows of a table (its region's file first), with the ingest's filter.
    private static List<XmlElement> Rows(M2dReader played, string locale, string file, string row) {
        XmlDocument? document = ClientListedRows.PlayedTable(played, locale, file);
        Assert.That(document, Is.Not.Null, $"the played client has no {file}");
        return document!.DocumentElement!.ChildNodes.OfType<XmlElement>().Where(node => node.Name == row
            && FeatureLocaleFilter.FeatureEnabled(node.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(node.GetAttribute("locale"))).ToList();
    }

    private static int Int(XmlElement node, string name) => int.TryParse(node.GetAttribute(name), out int value) ? value : 0;

    private static int Int(XmlElement? node, string name, string child) =>
        node?.ChildNodes.OfType<XmlElement>().FirstOrDefault(element => element.Name == child) is { } element ? Int(element, name) : 0;

    // Every box of the client's table with its drop box, shop and coin (one row per id in these tables).
    [Test]
    public void Gacha_HoldsThePlayedClientsBoxes() {
        List<XmlElement> rows = data!.GachaRows;
        Assert.That(rows.Select(row => row.GetAttribute("randomBoxID")).Distinct().Count(), Is.EqualTo(rows.Count), "an id with two rows: pick it as the client does here");
        var wrong = new List<string>();
        foreach (XmlElement row in rows) {
            int id = Int(row, "randomBoxID");
            if (!data!.Gacha.Entries.TryGetValue(id, out GachaInfoTable.Entry? entry)) {
                wrong.Add($"{id} missing");
                continue;
            }
            int coin = Int(row, "coinItemID");
            int amount = coin == 0 ? 0 : row.HasAttribute("coinItemAmount") && row.GetAttribute("coinItemAmount") != "" ? Int(row, "coinItemAmount") : 1;
            if ((entry.RandomBoxGroup, entry.DropBoxId, entry.ShopId, entry.CoinItemId, entry.CoinItemAmount)
                != (Int(row, "randomBoxGroup"), Int(row, "individualDropBoxID"), Int(row, "shopID"), coin, amount)) {
                wrong.Add($"{id}: {entry}");
            }
        }
        TestContext.Out.WriteLine($"{data!.Locale}: {rows.Count} played client boxes, {data.Gacha.Entries.Count} ingested");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(30)));
            Assert.That(data.Gacha.Entries.Count, Is.EqualTo(rows.Count));
        });
    }

    // Every scroll id with the last row's recipe, reward, meso and required items.
    [Test]
    public void Exchange_HoldsThePlayedClientsScrolls() {
        var rows = new Dictionary<int, XmlElement>();
        foreach (XmlElement row in data!.ExchangeRows) {
            rows[Int(row, "id")] = row;
        }
        var wrong = new List<string>();
        foreach ((int id, XmlElement row) in rows) {
            if (!data!.Exchange.Entries.TryGetValue(id, out ItemExchangeScrollMetadata? entry)) {
                wrong.Add($"{id} missing");
                continue;
            }
            XmlElement? require = row.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == "require");
            List<(int, int)> items = require?.ChildNodes.OfType<XmlElement>().Where(node => node.Name == "item")
                .Select(node => node.GetAttribute("id").Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Where(parts => parts.Length == 3 && int.TryParse(parts[0].Split(':')[0], out int item) && item != 0)
                .Select(parts => (int.Parse(parts[0].Split(':')[0]), int.Parse(parts[2]))).ToList() ?? [];
            long meso = require != null && long.TryParse(require.GetAttribute("meso"), out long value) ? value : 0;
            if (entry.RecipeScroll.ItemId != Int(row, "id", "receipe") || entry.RewardItem.ItemId != Int(row, "id", "exchange")
                || entry.RewardItem.Amount != Int(row, "count", "exchange") || entry.RequiredMeso != meso
                || !entry.RequiredItems.Select(item => (item.ItemId, item.Amount)).SequenceEqual(items)
                || (entry.RequireEquip?.ItemId ?? 0) != Int(row, "id", "requireEquip")) {
                wrong.Add($"{id}");
            }
        }
        TestContext.Out.WriteLine($"{data!.Locale}: {rows.Count} played client scroll ids, {data.Exchange.Entries.Count} ingested");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(30)));
            Assert.That(data.Exchange.Entries.Count, Is.EqualTo(rows.Count));
        });
    }

    // Every transform row in file order with its inputs and outputs.
    [Test]
    public void EnchantTransform_HoldsThePlayedClientsRows() {
        List<XmlElement> rows = data!.EnchantRows;
        Assert.That(data.Enchant.Entries, Has.Count.EqualTo(rows.Count), "a row stopped the load, or rows are missing");
        var wrong = new List<string>();
        for (int i = 0; i < rows.Count; i++) {
            XmlElement row = rows[i];
            ItemEnchantTransformTable.Entry entry = data.Enchant.Entries[i];
            int[] slots = row.GetAttribute("inputSlot").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            int[] ids = row.GetAttribute("inputItemId").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
            var outputs = new List<(int, int, int)> { (Int(row, "output1Id"), Int(row, "output1Rank"), Int(row, "output1Count")) };
            if (Int(row, "output2Id") != 0 && Int(row, "output2Rank") != 0 && Int(row, "output2Count") != 0) {
                outputs.Add((Int(row, "output2Id"), Int(row, "output2Rank"), Int(row, "output2Count")));
            }
            if (entry.Rarity != Int(row, "inputRank") || entry.LimitLevel != Int(row, "inputLimitLevel") || entry.EnchantLevel != Int(row, "inputEnchantLevel")
                || !entry.Slots.SequenceEqual(slots) || !entry.ItemIds.SequenceEqual(ids) || entry.NeedMeso != long.Parse(row.GetAttribute("needMeso"))
                || !entry.Outputs.Select(output => (output.ItemId, output.Rarity, output.Amount)).SequenceEqual(outputs)) {
                wrong.Add($"row {i}");
            }
        }
        TestContext.Out.WriteLine($"{data.Locale}: {rows.Count} played client transform rows");
        Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(30)));
    }
}
