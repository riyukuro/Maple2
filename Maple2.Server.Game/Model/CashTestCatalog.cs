using System.Collections.Concurrent;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Game.Model;

// A cash shop product as the cash shop window reads it (CCashSaleProduct / CCashProductData, client/commonfiles/cashproductdata.cpp).
// Prices are merets. Global stock uses LimitType 3; per-account (1) and per-character (2) purchase caps use
// BuyLimitType / BuyLimitMax / BuyLimitResetType (or LimitType 1/2 with LimitTotal) and persist in cash-buy-limit-history.
public sealed record CashProduct(
    int Id, int ItemId, string Name, int Price, int SalePrice, byte SaleTag, int Slot, int Page, bool GiftAllowed, bool Refundable,
    long Start, long End, byte LimitType, int LimitTotal, int LimitSold = 0, long ListTime = 1430406000,
    CashBuyLimitType BuyLimitType = CashBuyLimitType.None, int BuyLimitMax = 0, ResetType BuyLimitResetType = ResetType.Default) {
    public CashBuyLimitType EffectiveBuyLimitType => BuyLimitType != CashBuyLimitType.None
        ? BuyLimitType
        : LimitType is (byte) CashBuyLimitType.Account or (byte) CashBuyLimitType.Character
            ? (CashBuyLimitType) LimitType
            : CashBuyLimitType.None;

    public int EffectiveBuyLimitMax => BuyLimitType != CashBuyLimitType.None
        ? BuyLimitMax
        : LimitType is (byte) CashBuyLimitType.Account or (byte) CashBuyLimitType.Character
            ? LimitTotal
            : 0;

    public bool HasBuyLimit => EffectiveBuyLimitType != CashBuyLimitType.None && EffectiveBuyLimitMax > 0;
}

// A test cash shop catalog for test servers, off by default (Target.CashTestCatalog, the CASH_TEST_CATALOG setting).
// Every item is a real item of the KMS item data; each product has an id the client keys it by.
//
// The cases it holds, each with the client code that branches on it (client/ms2/uicashshopdialog.cpp,
// client/ms2/cashinventorybag.cpp, client/commonfiles/cashproductdata.cpp):
//  - Tabs: Page 1, 2 and 3 are the window's three tabs (UICashShopDialog::FUN_1410360c0, uicashshopdialog.cpp:825). Page 1 shows
//    5 products and the others 6, in the order of their Slot; page 1 is full (1-5), page 2 is full (6 shown), page 3 is part full.
//  - A sale price below the list price: 90000001 (SalePrice < Price shows the list price struck out, uicashshopdialog.cpp:858).
//  - The sale tag: 19, 20 and 90000001 have SaleTag 1, the others 0 (the saleTag member of the row, uicashshopdialog.cpp:851).
//  - Limited stock: 90000002 (LimitType 3, 3 in stock, none sold: the row is limited, uicashshopdialog.cpp:862).
//  - Sold out: 90000003 (LimitType 3 and LimitSold >= LimitTotal sets the soldout member, uicashshopdialog.cpp:862).
//  - A package: 19, 20 and 30000006 are boxes that open into several items (the item data's OpenItemBox function);
//    a product carries one item id, so a package is a box item.
//  - A gift: every product but 90000004 allows a gift (the byte read at +0x4c, SetEnableGift(==1) in the bill).
//  - A gift refused: 90000004 (GiftAllowed false).
//  - Refundable: every product but 90000004 (the byte read at +0x50; a refund is allowed when it is not 0).
//  - Not for sale yet: 90000005 (Start is after now; the product is not listed, FUN_140b06680, cashinventorybag.cpp:425).
//  - Sale over: 90000006 (End is before now; not listed and not bought, the same check).
public static class CashTestCatalog {
    private const long Open = 1430406000;
    internal const long Forever = 4102412399;

    public static IReadOnlyList<CashProduct> Products { get; } = [
        new(1, 20300013, "5-Rotors-Walkie-talkie Pack", 1000, 1000, 0, 1, 1, true, true, Open, Forever, 0, 0),
        new(2, 20300014, "25-Rotors-Walkie-talkie Pack", 5000, 5000, 0, 2, 1, true, true, Open, Forever, 0, 0),
        new(3, 20300015, "50-Rotors-Walkie-talkie Pack", 10000, 10000, 0, 3, 1, true, true, Open, Forever, 0, 0),
        new(4, 20300016, "100-Rotors-Walkie-talkie Pack", 20000, 20000, 0, 4, 1, true, true, Open, Forever, 0, 0),
        new(5, 20300017, "150-Rotors-Walkie-talkie Pack", 30000, 30000, 0, 5, 1, true, true, Open, Forever, 0, 0),
        new(19, 20300320, "Dungeon Souvenir Chest", 50000, 50000, 1, 6, 2, true, true, 1623279600, Forever, 0, 0),
        new(20, 20300321, "Dungeon Souvenir Chest", 100000, 100000, 1, 7, 2, true, true, 1623279600, Forever, 0, 0),
        new(30000003, 20300052, "1-slot Character Card", 7900, 7900, 0, 11, 2, true, true, Open, Forever, 0, 0),
        new(30000005, 20300007, "Gender Change Voucher", 14900, 14900, 0, 13, 2, true, true, Open, Forever, 0, 0),
        new(30000006, 20300101, "Gender Change Voucher Package", 20800, 20800, 0, 14, 2, true, true, Open, Forever, 0, 0),
        new(30000015, 20300006, "Name Change Voucher", 9900, 9900, 0, 12, 2, true, true, 1577804399, Forever, 0, 0),
        new(30000013, 20302746, "Guild Name Change Voucher", 12900, 12900, 0, 18, 3, true, true, 1564012800, Forever, 0, 0, ListTime: 1564012800),
        new(90000001, 20300052, "1-slot Character Card", 7900, 5900, 1, 19, 3, true, true, Open, Forever, 0, 0),
        new(90000002, 20300006, "Name Change Voucher", 9900, 9900, 0, 20, 3, true, true, Open, Forever, 3, 3,
            BuyLimitType: CashBuyLimitType.Character, BuyLimitMax: 3, BuyLimitResetType: ResetType.Default),
        new(90000003, 20300007, "Gender Change Voucher", 14900, 14900, 0, 21, 3, true, true, Open, Forever, 3, 1, 1),
        new(90000004, 20300052, "1-slot Character Card", 7900, 7900, 0, 22, 3, false, false, Open, Forever, 0, 0),
        new(90000005, 20300006, "Name Change Voucher", 9900, 9900, 0, 23, 3, true, true, 4070908800, Forever, 0, 0),
        new(90000006, 20300007, "Gender Change Voucher", 14900, 14900, 0, 24, 3, true, true, Open, 1577804399, 0, 0),
    ];

    // The most pieces of a product one buy or gift takes. The window sends 1.
    public const int MaxQuantity = 99;

    // The pieces of each limited product bought since the server started. Not stored: the catalog is for tests.
    private static readonly ConcurrentDictionary<int, int> sold = new();
    private static readonly object stock = new();

    public static CashProduct? Find(int id) => Products.FirstOrDefault(product => product.Id == id);

    // True when the product is on sale at this time (epoch seconds), the check of FUN_140b06680 (cashinventorybag.cpp:425).
    public static bool OnSale(CashProduct product, long now) => now >= product.Start && now < product.End;

    // The pieces still in stock, or int.MaxValue for a product without a limit.
    public static int Remaining(CashProduct product) {
        if (product.LimitType != 3) {
            return int.MaxValue;
        }
        lock (stock) {
            return Math.Max(0, product.LimitTotal - Sold(product));
        }
    }

    // Sold pieces as the window shows them: the start value plus every buy since.
    public static int Sold(CashProduct product) => product.LimitSold + sold.GetValueOrDefault(product.Id);

    // Takes quantity pieces out of the stock; false (nothing taken) when fewer are left.
    public static bool TryReserve(CashProduct product, int quantity) {
        if (product.LimitType != 3) {
            return true;
        }
        lock (stock) {
            if (product.LimitTotal - Sold(product) < quantity) {
                return false;
            }
            sold[product.Id] = sold.GetValueOrDefault(product.Id) + quantity;
            return true;
        }
    }

    // Puts back what TryReserve took, for a buy that was not stored.
    public static void Release(CashProduct product, int quantity) {
        if (product.LimitType != 3) {
            return;
        }
        lock (stock) {
            sold[product.Id] = Math.Max(0, sold.GetValueOrDefault(product.Id) - quantity);
        }
    }

    // The stock back to the start, for tests.
    public static void ResetStock() {
        lock (stock) {
            sold.Clear();
            randomSaleSold = 0;
        }
        lock (randomPickLock) {
            randomSalePicks.Clear();
        }
    }

    // ---- Meret Market random-sale test row (Target.CashTestCatalog, off by default) ----

    // One entry of table/Server/meratMarketRandomTable.xml (sn 1000200151: 31 equal-weight rows, rates 10..40,
    // effect levels 1 for 10..24, 2 for 25..34, 3 for 35..40).
    public readonly record struct RandomCouponEntry(int Id, int Rate, byte EffectLevel);

    public const int RandomSaleProductId = 90000007;
    public const int RandomSaleLimitTotal = 3;

    // Type 8 (random discount coupon) row shown on the Meret Market home page (tab 10, BlueGift background so no
    // system banner is needed) using a real KMS item (20300052, 1-slot Character Card). Only exposed when
    // Target.CashTestCatalog is true.
    public static MeretMarketItemMetadata RandomSaleProduct { get; } = new(
        Id: RandomSaleProductId,
        ParentId: 0,
        TabId: (int) MeretMarketCategory.Promo,
        Banner: string.Empty,
        BannerTag: MeretMarketBannerTag.BlueGift,
        ItemId: 20300052,
        Rarity: 1,
        Quantity: 1,
        BonusQuantity: 0,
        DurationInDays: 0,
        SaleTag: MeretMarketItemSaleTag.None,
        CurrencyType: MeretMarketCurrencyType.Meret,
        Price: 7900,
        SalePrice: 7900,
        SaleStartTime: Open,
        SaleEndTime: Forever,
        JobRequirement: (JobFilterFlag) ~0,
        RestockUnavailable: false,
        RequireMinLevel: 0,
        RequireMaxLevel: 0,
        RequireAchievementId: 0,
        RequireAchievementRank: 0,
        PcCafe: false,
        Giftable: false,
        ShowSaleTime: false,
        PromoName: string.Empty,
        PromoStartTime: 0,
        PromoEndTime: 0,
        ProductType: 8);

    public static IReadOnlyList<RandomCouponEntry> RandomCouponEntries { get; } = Enumerable.Range(0, 31)
        .Select(index => {
            int rate = 10 + index;
            byte effectLevel = rate <= 24 ? (byte) 1 : rate <= 34 ? (byte) 2 : (byte) 3;
            return new RandomCouponEntry(index + 1, rate, effectLevel);
        })
        .ToArray();

    private static readonly object randomPickLock = new();
    private static readonly Dictionary<(long AccountId, int ProductId), RandomSalePick> randomSalePicks = new();
    private static int randomSaleSold;

    // The test random-sale product as a PremiumMarketItem, or null when the test catalog is off or the item is missing.
    public static PremiumMarketItem? RandomSaleItem(Func<int, ItemMetadata?> items) {
        if (!Target.CashTestCatalog) {
            return null;
        }
        return items(RandomSaleProduct.ItemId) is { } metadata ? new PremiumMarketItem(RandomSaleProduct, metadata) : null;
    }

    // ---- Meret Market interior-package preview test row (Target.CashTestCatalog, off by default) ----

    public const int InteriorPreviewProductId = 90000008;
    public const int InteriorPreviewItemId = 59300001;

    // Standard premium (type 1) UGCMapPackage item (59300001) on the Lifestyle tab (40600) so ASMeratMarketProduct
    // sets showPreview=true (asitemslot.cpp:2027) and UIMeratMarketDialog::OnClickPreview opens
    // UIInteriorPreviewDialog (uimeratmarketdialog.cpp:4035-4039). Only exposed when Target.CashTestCatalog is true.
    public static MeretMarketItemMetadata InteriorPreviewProduct { get; } = new(
        Id: InteriorPreviewProductId,
        ParentId: 0,
        TabId: (int) MeretMarketCategory.Lifestyle,
        Banner: string.Empty,
        BannerTag: MeretMarketBannerTag.None,
        ItemId: InteriorPreviewItemId,
        Rarity: 1,
        Quantity: 1,
        BonusQuantity: 0,
        DurationInDays: 0,
        SaleTag: MeretMarketItemSaleTag.None,
        CurrencyType: MeretMarketCurrencyType.Meret,
        Price: 1000,
        SalePrice: 1000,
        SaleStartTime: Open,
        SaleEndTime: Forever,
        JobRequirement: (JobFilterFlag) ~0,
        RestockUnavailable: false,
        RequireMinLevel: 0,
        RequireMaxLevel: 0,
        RequireAchievementId: 0,
        RequireAchievementRank: 0,
        PcCafe: false,
        Giftable: false,
        ShowSaleTime: false,
        PromoName: string.Empty,
        PromoStartTime: 0,
        PromoEndTime: 0,
        ProductType: 1);

    // The test UGCMapPackage product as a PremiumMarketItem, or null when the test catalog is off or the item is missing.
    public static PremiumMarketItem? InteriorPreviewItem(Func<int, ItemMetadata?> items) {
        if (!Target.CashTestCatalog) {
            return null;
        }
        return items(InteriorPreviewProduct.ItemId) is { } metadata ? new PremiumMarketItem(InteriorPreviewProduct, metadata) : null;
    }

    // All test Meret Market products currently enabled by Target.CashTestCatalog.
    public static IEnumerable<PremiumMarketItem> MeretMarketItems(Func<int, ItemMetadata?> items) {
        if (RandomSaleItem(items) is { } randomItem) {
            yield return randomItem;
        }
        if (InteriorPreviewItem(items) is { } interiorItem) {
            yield return interiorItem;
        }
    }

    public static PremiumMarketItem? FindMeretMarketItem(int id, Func<int, ItemMetadata?> items) => id switch {
        RandomSaleProductId => RandomSaleItem(items),
        InteriorPreviewProductId => InteriorPreviewItem(items),
        _ => null,
    };

    // Matches CDBPremiumProduct::IsRandomSaleExpired (meratmarketbasketinfo.cpp:830-837) and IsNotRecentDayChange
    // (timeutil.cpp:344-359): expired when no pick id or sale day is set, or when now is past saleDay and either more
    // than 24 hours later or on a different local calendar day.
    public static bool IsRandomSaleExpired(RandomSalePick? pick, DateTime now) {
        if (pick is not { SaleId: > 0, SaleDay: > 0 } current) {
            return true;
        }
        DateTime localNow = now.Kind == DateTimeKind.Utc ? now.ToLocalTime() : now;
        long nowEpoch = new DateTimeOffset(localNow).ToUnixTimeSeconds();
        if (nowEpoch <= current.SaleDay) {
            return false;
        }
        if (nowEpoch - current.SaleDay > 86_400) {
            return true;
        }
        return DateTimeOffset.FromUnixTimeSeconds(current.SaleDay).LocalDateTime.Date != localNow.Date;
    }

    public static RandomSalePick? GetRandomSalePick(long accountId, int productId, DateTime now) {
        lock (randomPickLock) {
            if (!randomSalePicks.TryGetValue((accountId, productId), out RandomSalePick pick)) {
                return null;
            }
            if (IsRandomSaleExpired(pick, now)) {
                randomSalePicks.Remove((accountId, productId));
                return null;
            }
            return pick;
        }
    }

    private const int RandomSalePickPruneThreshold = 1024;

    // Rolls and stores a daily pick for (accountId, productId). Returns false without mutating state if an unexpired
    // pick already exists today.
    public static bool TryCreateRandomSalePick(long accountId, int productId, DateTime now, Func<int, int>? nextIndex, out RandomSalePick pick) {
        lock (randomPickLock) {
            if (randomSalePicks.TryGetValue((accountId, productId), out RandomSalePick existing) && !IsRandomSaleExpired(existing, now)) {
                pick = default;
                return false;
            }
            if (randomSalePicks.Count >= RandomSalePickPruneThreshold) {
                List<(long AccountId, int ProductId)>? expired = null;
                foreach (KeyValuePair<(long AccountId, int ProductId), RandomSalePick> entry in randomSalePicks) {
                    if (IsRandomSaleExpired(entry.Value, now)) {
                        (expired ??= []).Add(entry.Key);
                    }
                }
                if (expired != null) {
                    foreach ((long AccountId, int ProductId) key in expired) {
                        randomSalePicks.Remove(key);
                    }
                }
            }
            int index = (nextIndex ?? Random.Shared.Next)(RandomCouponEntries.Count);
            if ((uint) index >= (uint) RandomCouponEntries.Count) {
                index = Math.Abs(index) % RandomCouponEntries.Count;
            }
            RandomCouponEntry chosen = RandomCouponEntries[index];
            DateTime localNow = now.Kind == DateTimeKind.Utc ? now.ToLocalTime() : now;
            pick = new RandomSalePick(chosen.Id, chosen.Rate, chosen.EffectLevel, new DateTimeOffset(localNow).ToUnixTimeSeconds());
            randomSalePicks[(accountId, productId)] = pick;
            return true;
        }
    }

    public static int RandomSaleRemaining() {
        lock (stock) {
            return Math.Max(0, RandomSaleLimitTotal - randomSaleSold);
        }
    }

    public static bool TryReserveRandomSale(int quantity = 1) {
        if (quantity <= 0) {
            return false;
        }
        lock (stock) {
            if (RandomSaleLimitTotal - randomSaleSold < quantity) {
                return false;
            }
            randomSaleSold += quantity;
            return true;
        }
    }

    public static void ReleaseRandomSale(int quantity = 1) {
        if (quantity <= 0) {
            return;
        }
        lock (stock) {
            randomSaleSold = Math.Max(0, randomSaleSold - quantity);
        }
    }
}
