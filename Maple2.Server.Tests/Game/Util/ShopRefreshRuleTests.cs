using System;
using Maple2.Database.Extensions;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

public class ShopRefreshRuleTests {
    private static readonly DateTime Noon = new(2026, 3, 4, 12, 0, 0, DateTimeKind.Local);

    [TestCase(3600, ExpectedResult = false)]
    [TestCase(10, ExpectedResult = false)]
    [TestCase(3, ExpectedResult = true)] // the client's clock may run a little ahead
    [TestCase(-1, ExpectedResult = true)]
    public bool TheRestockTime(int secondsAhead) {
        return ShopRules.RefreshRestocks(Noon.AddSeconds(secondsAhead).ToEpochSeconds(), false, Noon.Date, Noon);
    }

    // A shop with its reset limited also restocks once per change of the day, whatever its restock time.
    [TestCase(true, 0, ExpectedResult = false)]
    [TestCase(true, -1, ExpectedResult = true)]
    [TestCase(false, -1, ExpectedResult = false)]
    public bool TheDayChange(bool resetLimited, int listDay) {
        return ShopRules.RefreshRestocks(Noon.AddDays(3).ToEpochSeconds(), resetLimited, Noon.Date.AddDays(listDay), Noon);
    }
}
