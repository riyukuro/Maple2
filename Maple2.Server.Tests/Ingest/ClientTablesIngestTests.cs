using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The tables the ingest reads from the played client's data through Ms2.Formats.Tables (third_party): the played
// client's table file (its region's first), else the data pack's, read as the client's loader reads it.
//   gacha_info.xml             ItemGachaBoxTable::Load (0x14059dea0, itemgachaboxtable.cpp:82)
//   itemexchangescrolltable.xml CItemExchangeScrollTable::Load (0x1405951f0, itemexchangescrolltable.cpp:88)
//   itemenchanttransform.xml   CItemEnchantTransformTable::LoadItemEnchantTransform (0x140591630, itemenchanttransformtable.cpp:97)
// Before, the server read the data pack's copy only, so a row only the played client has was missing.
[NonParallelizable]
public class ClientTablesIngestTests {
    private static string Table(params string[] rows) => "<ms2>" + string.Concat(rows) + "</ms2>";

    // The data pack has the file's one row "pack"; the played client's table is "played" (none when null).
    private static T Ingest<T>(string method, string file, string pack, string? played, string locale = "KR") {
        string oldLocale = FeatureLocaleFilter.Locale;
        string root = Directory.CreateTempSubdirectory("ms2-client-table-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = locale;
            string data = TestPacks.Create(root, "data", ($"table/{file}", Table(pack)), ($"table/{locale.ToLowerInvariant()}/other.xml", "<ms2 />"));
            string playedPack = TestPacks.Create(root, "played", ($"table/{file}", played ?? Table()), ("table/other.xml", "<ms2 />"));
            using var dataReader = new M2dReader(data);
            using M2dReader? playedReader = played == null ? null : new M2dReader(playedPack);
            PackTables.Load(dataReader, locale);
            var mapper = new TableMapper(dataReader, "en", playedReader, null, locale);
            MethodInfo parse = typeof(TableMapper).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!;
            return (T) parse.Invoke(mapper, null)!;
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    private static string Box(int id, string extra) => $"<randomBox randomBoxID=\"{id}\" randomBoxGroup=\"1\" ui=\"1\" {extra} />";

    private static GachaInfoTable Gacha(string? played) =>
        Ingest<GachaInfoTable>("ParseGachaInfoTable", "gacha_info.xml",
            Box(1001, "individualDropBoxID=\"5\" shopID=\"\" coinItemID=\"\" coinItemAmount=\"\""), played);

    // The played client's boxes: a row the pack also has takes the client's values, a row only the client has is
    // added, a coin with no amount is 1 (the loader's default), and a box with no coin has no coin amount.
    [Test]
    public void Gacha_TakesThePlayedClientsBoxes() {
        GachaInfoTable table = Gacha(Table(
            Box(1001, "individualDropBoxID=\"6\""),
            Box(1002, "individualDropBoxID=\"7\" shopID=\"101002\" coinItemID=\"22201002\""),
            Box(1003, "individualDropBoxID=\"8\" locale=\"CN\""),
            Box(1004, "individualDropBoxID=\"9\" locale=\"KR\"")));
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 1001, 1002, 1004 }));
            Assert.That(table.Entries[1001].DropBoxId, Is.EqualTo(6));
            Assert.That(table.Entries[1001].CoinItemAmount, Is.Zero);
            Assert.That(table.Entries[1002].ShopId, Is.EqualTo(101002));
            Assert.That(table.Entries[1002].CoinItemId, Is.EqualTo(22201002));
            Assert.That(table.Entries[1002].CoinItemAmount, Is.EqualTo(1));
        });
    }

    // Without a played client's table the data pack's is read the same way (the GMS2 profile).
    [Test]
    public void Gacha_WithoutAPlayedPack_ReadsTheDataPack() {
        GachaInfoTable table = Gacha(null);
        Assert.That(table.Entries.Keys, Is.EqualTo(new[] { 1001 }));
        Assert.That(table.Entries[1001].DropBoxId, Is.EqualTo(5));
    }

    private static string Scroll(int id, string reward, string items, string attributes = "") =>
        $"<exchange id=\"{id}\" type=\"exchange\" {attributes}><receipe id=\"{id}\" rank=\"5\" count=\"1\" />"
        + "<requireEquip id=\"\" rank=\"\" count=\"\" />"
        + $"<exchange id=\"{reward}\" rank=\"5\" count=\"2\" /><require meso=\"1000\">{items}</require></exchange>";

    private static ItemExchangeScrollTable Exchange(string? played) =>
        Ingest<ItemExchangeScrollTable>("ParseItemExchangeScrollTable", "itemexchangescrolltable.xml",
            Scroll(30000576, "13100195", "<item id=\"36000063,5,4\" />"), played);

    // A later available row of an id replaces the earlier one; a required item needs three parts and an id, and its
    // tag follows the id after a colon.
    [Test]
    public void Exchange_TakesThePlayedClientsRows() {
        ItemExchangeScrollTable table = Exchange(Table(
            Scroll(30000576, "13100195", "<item id=\"36000063,5,4\" />"),
            Scroll(30000577, "13200190", "<item id=\"36000064,5,4\" /><item id=\"0,1,1\" /><item id=\"40100003:BlueCrystal,3,999\" /><item id=\"30000575,4\" />"),
            Scroll(30000576, "13100196", "<item id=\"36000063,5,4\" />"),
            Scroll(30000578, "13200191", "", "locale=\"JP\"")));
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 30000576, 30000577 }));
            Assert.That(table.Entries[30000576].RewardItem.ItemId, Is.EqualTo(13100196));
            Assert.That(table.Entries[30000577].RewardItem.Amount, Is.EqualTo(2));
            Assert.That(table.Entries[30000577].RequiredMeso, Is.EqualTo(1000));
            Assert.That(table.Entries[30000577].RequiredItems.Select(item => (item.ItemId, item.Tag, (int) item.Rarity, item.Amount)), Is.EqualTo(new[] {
                (36000064, ItemTag.None, 5, 4),
                (40100003, ItemTag.BlueCrystal, 3, 999),
            }));
            Assert.That(table.Entries[30000577].RequireEquip, Is.Null);
        });
    }

    private static string Transform(int rank, int enchant, string outputs, string attributes = "") =>
        $"<transform inputRank=\"{rank}\" inputLimitLevel=\"50\" inputEnchantLevel=\"{enchant}\" inputSlot=\"14,15\" "
        + $"inputItemId=\"11400411,11400412\" needMeso=\"12500000\" {outputs} {attributes} />";

    private static ItemEnchantTransformTable Enchant(string? played) =>
        Ingest<ItemEnchantTransformTable>("ParseItemEnchantTransform", "itemenchanttransform.xml",
            Transform(5, 9, "output1Id=\"31000796\" output1Rank=\"6\" output1Count=\"1\""), played);

    // Every available row in file order; a second output counts only with its id, rank and count.
    [Test]
    public void EnchantTransform_TakesThePlayedClientsRows() {
        ItemEnchantTransformTable table = Enchant(Table(
            Transform(5, 9, "output1Id=\"31000796\" output1Rank=\"6\" output1Count=\"1\""),
            Transform(5, 10, "output1Id=\"31000797\" output1Rank=\"6\" output1Count=\"1\" output2Id=\"31000800\" output2Rank=\"6\""),
            Transform(5, 11, "output1Id=\"31000798\" output1Rank=\"6\" output1Count=\"1\" output2Id=\"31000801\" output2Rank=\"6\" output2Count=\"2\""),
            Transform(5, 12, "output1Id=\"31000799\" output1Rank=\"6\" output1Count=\"1\"", "locale=\"CN\"")));
        Assert.Multiple(() => {
            Assert.That(table.Entries.Select(entry => entry.EnchantLevel), Is.EqualTo(new[] { 9, 10, 11 }));
            Assert.That(table.Entries[1].Outputs.Select(output => output.ItemId), Is.EqualTo(new[] { 31000797 }));
            Assert.That(table.Entries[2].Outputs.Select(output => (output.ItemId, output.Amount)), Is.EqualTo(new[] { (31000798, 1), (31000801, 2) }));
            Assert.That(table.Entries[2].Slots, Is.EqualTo(new[] { 14, 15 }));
            Assert.That(table.Entries[2].NeedMeso, Is.EqualTo(12500000));
        });
    }

    // A row with no first output stops the client's load: the client has no transform table, so the server has none.
    [Test]
    public void EnchantTransform_ARowThatStopsTheClientsLoad_LeavesNoTable() {
        ItemEnchantTransformTable table = Enchant(Table(
            Transform(5, 9, "output1Id=\"31000796\" output1Rank=\"6\" output1Count=\"1\""),
            Transform(5, 10, "output1Id=\"31000797\" output1Rank=\"6\"")));
        Assert.That(table.Entries, Is.Empty);
    }
}
