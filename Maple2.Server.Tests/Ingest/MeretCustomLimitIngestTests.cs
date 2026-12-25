using System.Collections.Generic;
using System.IO;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.Xml.Table.Server;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The optional buy limit attributes of table/Server/shop_merat_custom.xml.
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
