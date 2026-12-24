using System;
using System.Linq;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Parser.Xml.Table.Server;
using Maple2.Model.Enum;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The shop rows of shop_game_info (ServerTableMapper.MapShop).
public class ShopIngestTests {
    // useLuaResetPayment turns on the restock price tiers (Shop.RestockCost), as the client reads it into the
    // multiplier flag; a shop without it keeps the table's price. Before, the flag was always off.
    [TestCase(true)]
    [TestCase(false)]
    public void MapShop_ReadsTheTieredRestockFlag(bool tiered) {
        ShopMetadata shop = ServerTableMapper.MapShop(new ShopGameInfo {
            shopID = 900001,
            resetEnable = true,
            resetType = 1,
            resetPaymentType = 5,
            resetPrice = 300,
            useLuaResetPayment = tiered,
        });

        Assert.That(shop.RestockData.EnablePriceMultiplier, Is.EqualTo(tiered));
        var instanced = new Shop(shop) { RestockCount = 5 };
        Assert.That(instanced.RestockCost, Is.EqualTo(tiered ? (ShopCurrencyType.Rue, 10) : (ShopCurrencyType.Rue, 300)));
    }

    private static RestrictedBuyData? Period(string start = "", string end = "", params string[] partTime) =>
        ServerTableMapper.MapBuyPeriod(new ShopGame.Item { startDate = start, endDate = end, partTime = partTime, dayOfWeek = [] }, 900001);

    [Test]
    public void MapBuyPeriod_WithoutOne_IsNull() {
        Assert.That(Period(), Is.Null);
    }

    // One date is enough, and the times of a day are whole seconds from midnight: 24:00:00 is the end of the day.
    [Test]
    public void MapBuyPeriod_ReadsOneDateAndTheTimesOfDay() {
        RestrictedBuyData start = Period(start: "2020-01-02-03-04-05")!, end = Period(end: "2020-01-02-03-04-05")!;
        RestrictedBuyData times = Period("", "", "12:30:15-18:00:00", "22:00:00-24:00:00")!;

        long date = new DateTimeOffset(new DateTime(2020, 1, 2, 3, 4, 5)).ToUnixTimeSeconds();
        Assert.Multiple(() => {
            Assert.That((start.StartTime, start.EndTime), Is.EqualTo((date, 0L)));
            Assert.That((end.StartTime, end.EndTime), Is.EqualTo((0L, date)));
            Assert.That(times.TimeRanges.Select(range => (range.StartTimeOfDay, range.EndTimeOfDay)), Is.EqualTo(new[] { (45015, 64800), (79200, 86400) }));
        });
    }

    [Test]
    public void ParsePartTimes_EndOfTheDay() {
        Assert.That(ServerTableMapper.ParsePartTimes("20:00:00-24:00:00"), Is.EqualTo(new[] { new PartTimeWindow(TimeSpan.FromHours(20), TimeSpan.FromHours(24)) }));
    }
}
