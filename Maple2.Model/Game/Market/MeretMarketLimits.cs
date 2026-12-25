using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Game;

// A stored count of a limited Meret Market product: the buys of an account, a character or (None) of all buyers.
public readonly record struct MeretMarketBuys(CashBuyLimitType Owner, int MarketId, int Count, long LastBuy);

// One count a buy takes: refused when it is at Limit already; a count from before WindowStart (unix seconds) is 0.
public readonly record struct MeretMarketTake(CashBuyLimitType Owner, long OwnerId, int MarketId, int Limit, long WindowStart);

// The two counts the client is sent with a product: the player's own buys in the running window, and all buys of it.
public readonly record struct MeretMarketCounts(int Bought, int Sold);

// The buy limits of a premium product, as the client reads them (CMeratMarketPremiumProduct::IsBuyLimitReached and
// IsLimitSoldOut, commonfiles/meratmarketbasketinfo.cpp): a count per account or character with its reset, and for a
// limited set (type 3) a stock for all buyers, which never resets. Both belong to the product: a buy of one of its
// bigger packs counts for it too.
public static class MeretMarketLimits {
    public static bool IsLimited(MeretMarketItemMetadata product) =>
        product.BuyLimitType != CashBuyLimitType.None || HasStock(product);

    private static bool HasStock(MeretMarketItemMetadata product) => product.ProductType == 3 && product.LimitCount != 0;

    // What one buy of the product takes: the player's own count first, then the stock.
    public static IReadOnlyList<MeretMarketTake> Takes(MeretMarketItemMetadata product, long accountId, long characterId, DateTimeOffset now) {
        var takes = new List<MeretMarketTake>();
        if (product.BuyLimitType != CashBuyLimitType.None) {
            takes.Add(new MeretMarketTake(product.BuyLimitType, product.BuyLimitType == CashBuyLimitType.Account ? accountId : characterId,
                product.Id, product.BuyLimitMax, CashBuyLimitRules.WindowStartEpoch(product.BuyLimitReset, now)));
        }
        if (HasStock(product)) {
            takes.Add(new MeretMarketTake(CashBuyLimitType.None, 0, product.Id, product.LimitCount, long.MinValue));
        }
        return takes;
    }

    public static MeretMarketCounts Counts(MeretMarketItemMetadata product, IEnumerable<MeretMarketBuys> stored, DateTimeOffset now) {
        long start = CashBuyLimitRules.WindowStartEpoch(product.BuyLimitReset, now);
        int bought = 0;
        int sold = 0;
        foreach (MeretMarketBuys buys in stored) {
            if (buys.MarketId != product.Id) {
                continue;
            }
            if (buys.Owner == CashBuyLimitType.None) {
                sold = HasStock(product) ? buys.Count : 0;
            } else if (buys.Owner == product.BuyLimitType && buys.LastBuy >= start) {
                bought = buys.Count;
            }
        }
        return new MeretMarketCounts(bought, sold);
    }
}
