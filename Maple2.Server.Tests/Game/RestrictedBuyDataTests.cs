using System;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game.Shop;

namespace Maple2.Server.Tests.Game;

// When a shop row with a buy period is sold (RestrictedBuyData.CanBuy), second for second as the client's own test of the
// period (CNpcShopBuyPeriod): the first second of a date or a time of day counts, the last does not.
public class RestrictedBuyDataTests {
    // A Wednesday.
    private static readonly DateTime Noon = new(2020, 1, 15, 12, 0, 0);

    private static long Seconds(DateTime time) => new DateTimeOffset(time).ToUnixTimeSeconds();

    private static RestrictedBuyData Period(DateTime? start = null, DateTime? end = null, (int, int)[]? times = null, params DayOfWeek[] days) => new() {
        StartTime = start is { } from ? Seconds(from) : 0,
        EndTime = end is { } to ? Seconds(to) : 0,
        TimeRanges = (times ?? []).Select(range => new BuyTimeOfDay(range.Item1, range.Item2)).ToList(),
        Days = days.Select(day => (ShopBuyDay) ((int) day + 1)).ToList(),
    };

    [TestCase(-1, false)]
    [TestCase(0, true)]
    [TestCase(3599, true)]
    [TestCase(3600, false)]
    public void BetweenTwoDates(int second, bool sold) {
        Assert.That(Period(Noon, Noon.AddHours(1)).CanBuy(Noon.AddSeconds(second)), Is.EqualTo(sold));
    }

    [TestCase(-1, true)]
    [TestCase(0, false)]
    public void WithAnEndOnly(int second, bool sold) {
        Assert.That(Period(end: Noon).CanBuy(Noon.AddSeconds(second)), Is.EqualTo(sold));
    }

    // The client looks at a start without an end only when the row has a schedule too.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void BeforeAStartWithoutAnEnd(bool schedule, bool sold) {
        RestrictedBuyData period = schedule ? Period(Noon, times: [(0, 86400)]) : Period(Noon);

        Assert.That((period.CanBuy(Noon.AddSeconds(-1)), period.CanBuy(Noon)), Is.EqualTo((sold, true)));
    }

    [TestCase(-1, false)]
    [TestCase(0, true)]
    [TestCase(59, true)]
    [TestCase(60, false)]
    public void WithinATimeOfDay(int second, bool sold) {
        Assert.That(Period(times: [(43200, 43260)]).CanBuy(Noon.AddSeconds(second)), Is.EqualTo(sold));
    }

    // Up to 24:00:00 the last second of the day is sold.
    [Test]
    public void UpToTheEndOfTheDay() {
        RestrictedBuyData period = Period(times: [(79200, 86400)]);

        Assert.That((period.CanBuy(Noon.Date.AddHours(22).AddSeconds(-1)), period.CanBuy(Noon.Date.AddDays(1).AddSeconds(-1)), period.CanBuy(Noon.Date)),
            Is.EqualTo((false, true, false)));
    }

    // A range that ends before it starts is over from its end on, and before that it has not begun: never sold. Two ranges
    // make a sale past midnight.
    [Test]
    public void PastMidnight() {
        DateTime late = Noon.Date.AddHours(23), early = Noon.Date.AddHours(1);
        RestrictedBuyData one = Period(times: [(79200, 7200)]), two = Period(times: [(0, 7200), (79200, 86400)]);

        Assert.That((one.CanBuy(late), one.CanBuy(early), two.CanBuy(late), two.CanBuy(early), two.CanBuy(Noon)), Is.EqualTo((false, false, true, true, false)));
    }

    [TestCase(DayOfWeek.Wednesday, true)]
    [TestCase(DayOfWeek.Thursday, false)]
    public void OnADay(DayOfWeek day, bool sold) {
        Assert.That(Period(days: day).CanBuy(Noon), Is.EqualTo(sold));
        Assert.That(Period(times: [(43200, 43260)], days: day).CanBuy(Noon), Is.EqualTo(sold));
    }

    // All seven days are no limit beside a time of day, and an empty window without one.
    [TestCase(true)]
    [TestCase(false)]
    public void OnAllDays(bool time) {
        Assert.That(Period(times: time ? [(43200, 43260)] : [], days: Enum.GetValues<DayOfWeek>()).CanBuy(Noon), Is.EqualTo(time));
    }
}
