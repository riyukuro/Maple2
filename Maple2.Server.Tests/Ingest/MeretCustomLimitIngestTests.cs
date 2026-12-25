using System.Collections.Generic;
using System.IO;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.Xml.Table.Server;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The optional buy limit and limited set attributes of table/Server/shop_merat_custom.xml.
public class MeretCustomLimitIngestTests {
    private static Dictionary<int, ServerTableMapper.MeretCustomLimit> Limits(string attributes) =>
        ServerTableMapper.MeretCustomLimits($"<ms2><item id=\"143051\" /><item id=\"143052\" {attributes} /></ms2>");

    [Test]
    public void ARowsLimit_IsRead() {
        Assert.That(Limits("buyLimit=\"2\" buyLimitMax=\"5\" buyLimitReset=\"2\""), Is.EqualTo(new Dictionary<int, ServerTableMapper.MeretCustomLimit> {
            [143052] = new(CashBuyLimitType.Character, 5, ResetType.Week),
        }));
    }

    [Test]
    public void ARowWithoutTheAttributes_HasNoLimit() {
        Assert.That(Limits(""), Is.Empty);
    }

    // A limit that cannot be read stops the ingest: it must not become an unlimited product.
    [TestCase("buyLimit=\"3\" buyLimitMax=\"5\"")]
    [TestCase("buyLimit=\"257\" buyLimitMax=\"5\"")]
    [TestCase("buyLimit=\"1\"")]
    [TestCase("buyLimitMax=\"5\"")]
    [TestCase("buyLimit=\"1\" buyLimitMax=\"-1\"")]
    [TestCase("buyLimit=\"1\" buyLimitMax=\"5\" buyLimitReset=\"4\"")]
    public void AnInvalidLimit_StopsTheIngest(string attributes) {
        Assert.Throws<InvalidDataException>(() => Limits(attributes));
    }

    // Two rows of one id (for two locales) that differ: which of them the shop's row is made from is not known here. A
    // limit on a bigger pack would be read by nobody.
    [TestCase("<item id=\"1\" buyLimit=\"1\" buyLimitMax=\"5\" /><item id=\"1\" />")]
    [TestCase("<item id=\"1\" /><item id=\"1\" productType=\"3\" />")]
    [TestCase("<item id=\"1\"><additionalQuantity id=\"2\" buyLimit=\"1\" buyLimitMax=\"5\" /></item>")]
    [TestCase("<item id=\"1\"><additionalQuantity id=\"2\" limitCount=\"5\" /></item>")]
    public void ALimitThatIsNotTheProducts_StopsTheIngest(string rows) {
        Assert.Throws<InvalidDataException>(() => ServerTableMapper.MeretCustomLimits($"<ms2>{rows}</ms2>"));
    }

    [Test]
    public void TwoRowsOfOneIdWithTheSameLimit_AreRead() {
        const string row = "<item id=\"1\" buyLimit=\"1\" buyLimitMax=\"5\" />";
        Assert.That(ServerTableMapper.MeretCustomLimits($"<ms2>{row}{row}</ms2>"), Has.Count.EqualTo(1));
    }

    [TestCase("productType=\"3\"", 0)]
    [TestCase("productType=\"3\" limitCount=\"50\"", 50)]
    public void ASet_IsRead(string attributes, int count) {
        Assert.That(Limits(attributes), Is.EqualTo(new Dictionary<int, ServerTableMapper.MeretCustomLimit> {
            [143052] = new(CashBuyLimitType.None, 0, ResetType.Default, 3, count),
        }));
    }

    // The client's types 6 to 8 need state the shop does not have; a stock belongs to a set only.
    [TestCase("productType=\"0\"")]
    [TestCase("productType=\"6\"")]
    [TestCase("productType=\"8\"")]
    [TestCase("productType=\"259\"")]
    [TestCase("limitCount=\"5\"")]
    [TestCase("productType=\"3\" limitCount=\"-1\"")]
    public void AnUnknownTypeOrStock_StopsTheIngest(string attributes) {
        Assert.Throws<InvalidDataException>(() => Limits(attributes));
    }

    private static ShopMeretCustom Set(params ShopMeretCustom[] contents) =>
        new() { id = 143052, itemID = 20000001, grade = 4, quantity = 1, price = 500, tabID = 7, additionalQuantity = [.. contents] };

    // A set's rows keep their own item; the rows of any other product are packs of the parent's.
    [TestCase("productType=\"3\" limitCount=\"50\"", 20000002, 3)]
    [TestCase("", 20000001, 4)]
    public void ASetsRows_KeepTheirOwnItem(string attributes, int itemId, int rarity) {
        ShopMeretCustom item = Set(new ShopMeretCustom { id = 143061, itemID = 20000002, grade = 3, quantity = 2 });

        MeretMarketTable table = ServerTableMapper.MapMeretCustomShop([(143052, item)], Limits(attributes));

        Assert.Multiple(() => {
            Assert.That(table.Entries[143052].ProductType, Is.EqualTo(itemId == 20000002 ? 3 : 1));
            Assert.That(table.Entries[143052].LimitCount, Is.EqualTo(itemId == 20000002 ? 50 : 0));
            Assert.That(table.Entries[143061].ItemId, Is.EqualTo(itemId));
            Assert.That(table.Entries[143061].Rarity, Is.EqualTo(rarity));
            Assert.That(table.Entries[143061].ProductType, Is.EqualTo(1));
        });
    }

    [Test]
    public void ASetThatGivesNothing_StopsTheIngest() {
        Dictionary<int, ServerTableMapper.MeretCustomLimit> set = Limits("productType=\"3\"");

        Assert.Throws<InvalidDataException>(() => ServerTableMapper.MapMeretCustomShop([(143052, Set())], set));
        Assert.Throws<InvalidDataException>(() => ServerTableMapper.MapMeretCustomShop([(143052, Set(new ShopMeretCustom { id = 143061, quantity = 1 }))], set));
    }

    // The limit is the item's own; its bigger packs have none (their buys count for the item).
    [Test]
    public void TheLimit_IsOnTheItemNotItsPacks() {
        var item = new ShopMeretCustom { id = 143052, itemID = 20000001, quantity = 1, additionalQuantity = [new ShopMeretCustom { id = 143061, quantity = 10 }] };

        MeretMarketTable table = ServerTableMapper.MapMeretCustomShop([(143052, item)], Limits("buyLimit=\"1\" buyLimitMax=\"5\" buyLimitReset=\"1\""));

        Assert.Multiple(() => {
            Assert.That(table.Entries[143052].BuyLimitType, Is.EqualTo(CashBuyLimitType.Account));
            Assert.That(table.Entries[143052].BuyLimitMax, Is.EqualTo(5));
            Assert.That(table.Entries[143052].BuyLimitReset, Is.EqualTo(ResetType.Day));
            Assert.That(table.Entries[143061].ParentId, Is.EqualTo(143052));
            Assert.That(table.Entries[143061].BuyLimitType, Is.EqualTo(CashBuyLimitType.None));
        });
    }
}
