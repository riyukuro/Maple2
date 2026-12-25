using Maple2.Model.Enum;

namespace Maple2.Model.Validators;

// BlackMarket 0x005F.
public static class BlackMarketRules {
    // Fee rates are in 1/10000.
    private const int FullRate = 10000;

    // Mode 2: i64 item uid, i64 price of one, i32 count. The client's count box holds 1..owned.
    public static bool IsSaleCount(int count, int owned) {
        return count > 0 && count <= owned;
    }

    // A bound of 0 or below is not set.
    public static bool IsSalePrice(long price, long min, long max) {
        if (price <= 0) {
            return false;
        }
        if (min > 0 && price < min) {
            return false;
        }
        return max <= 0 || price <= max;
    }

    // The whole sale must fit a meso amount.
    public static bool IsSaleTotal(long price, int count) {
        return price > 0 && count > 0 && price <= long.MaxValue / count;
    }

    // The register button tests the sale's total, price of one times count, against BlackMarketSellMinPrice and
    // BlackMarketSellMaxPrice (BlackMarketPageItemRegister::OnClickRegister @0x140f13e70, box 0x930), then sends
    // the price of one: 4 at 50 each (200) passes a minimum of 100.
    public static bool IsSaleListing(long price, int count, long min, long max) {
        return IsSaleTotal(price, count) && IsSalePrice(price * count, min, max);
    }

    // The fee of a sale: total * rate / 10000, cut to a whole meso. The client's own fee function cuts too
    // (blackmarketitemoption.cpp:208), and so did the original server: 5% of 9999999 was 499999 and of 42490 was 2124
    // in recorded sale mails. In whole numbers, since a float holds 24 bits: from 16777217 mesos on it was off by some.
    // The two parts keep the product inside a long for every total.
    public static long SaleFee(long total, int rate) {
        if (total <= 0 || rate <= 0) {
            return 0;
        }
        return total / FullRate * rate + total % FullRate * rate / FullRate;
    }

    // The part of the fee a premium club seller does not pay (s_vip_dialog_benefit_desc): percent of the fee, cut to
    // a whole meso. Recorded: 1200000 of a fee of 6000000 at 20%.
    public static long PremiumFeeDiscount(long fee, int percent) {
        return fee <= 0 || percent <= 0 ? 0 : fee / 100 * percent + fee % 100 * percent / 100;
    }

    // filledScore: a custom music score that has been written (CItem::FUN_140525790; CanListOnBlackMarket refuses it).
    // locked: locked or still unlocking (the lock manager's CanUseItem). An item with no transfer record is refused:
    // the client's item always carries one (CanListOnBlackMarket, itemsocketsystemutil.cpp:2450).
    public static bool CanList(bool locked, bool hasTransfer, TransferFlag flag, int remainTrades, bool bound, bool filledScore = false) {
        if (locked || filledScore) {
            return false;
        }
        return hasTransfer && TradeRules.IsTradeable(flag, remainTrades, bound);
    }

    // The listings one character may have at once: the register button refuses a 29th with box 0x933 and this
    // number (BlackMarketPageItemRegister::OnClickRegister, uiblackmarketpage.cpp:1610), and error 21 shows the
    // same box (CBlackMarketMan::FUN_140a21ca0). The server counts the rows it holds, expired ones included; a
    // sold-out listing's row is deleted at the sale, so it leaves the count at once. The client counts a sold-out
    // entry until its own list is loaded again, so it refuses first, never later.
    public const int MaxListings = 28;

    public static bool CanAddListing(int listed) {
        return listed < MaxListings;
    }

    // Mode 5: i64 listing id, i32 count.
    public static bool IsPurchaseCount(int count, int listed) {
        return count > 0 && count <= listed;
    }

    // s_blackmarket_error_cannot_buy_ownProduct: no listing of a character on the same account.
    public static bool IsOwnListing(long listingAccountId, long accountId) {
        return listingAccountId == accountId;
    }
}
