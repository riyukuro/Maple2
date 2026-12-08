using Maple2.Model.Enum;

namespace Maple2.Model.Game;

// History scope byte of CMarketBuyLimitHistory / CDBMarketBuyLimitHistory
// (CMarketBuyLimitHistory::Merge @0x140268ca0, unit_140268b20_marketbuylimithistory.cpp:52;
// ASTooltip::FUN_1409e3050, astooltip.cpp:5051-5054): 1 = per account, 2 = per character.
public enum CashBuyLimitType : byte {
    None = 0,
    Account = 1,
    Character = 2,
}

// One persisted purchase row of a buy-limited cash shop product (CDBMarketBuyLimitHistory).
public class CashBuyLimitRecord {
    public long Id { get; set; }
    public long AccountId { get; set; }
    public long CharacterId { get; set; }
    public CashBuyLimitType LimitType { get; set; }
    public int ProductId { get; set; }
    public int Count { get; set; }
    public long ItemUid { get; set; }
    public long PurchaseTime { get; set; }
}

// Wire payload of Cash 0x00AD mode 0xC9 (CMarketBuyLimitHistory::Read @0x140268e70).
public sealed record CashBuyLimitHistoryEntry(
    long AccountId,
    long CharacterId,
    CashBuyLimitType Type,
    int ProductId,
    int Count,
    IReadOnlyList<long> ItemUids);

// Wire payload of Cash 0x00AD mode 0xCA (CDBMarketBuyLimitHistory::Read @0x140268a00).
public sealed record CashBuyLimitHistoryRow(
    long AccountId,
    long CharacterId,
    CashBuyLimitType Type,
    int ProductId,
    int Count,
    long ItemUid);

// Buy-limit window and aggregation rules for cash shop products, reusing VipGoodsRules.WindowStart
// for the shared Day / Week / Month / Default reset periods.
public static class CashBuyLimitRules {
    public static long WindowStartEpoch(ResetType resetType, DateTimeOffset now) {
        DateTime start = VipGoodsRules.WindowStart(resetType, now.LocalDateTime);
        return start == DateTime.MinValue ? long.MinValue : new DateTimeOffset(start).ToUnixTimeSeconds();
    }

    public static bool MatchesScope(CashBuyLimitRecord row, long accountId, long characterId, CashBuyLimitType limitType) =>
        row.AccountId == accountId
        && row.LimitType == limitType
        && (limitType != CashBuyLimitType.Character || row.CharacterId == characterId);

    public static int Bought(
        IEnumerable<CashBuyLimitRecord> records,
        long accountId,
        long characterId,
        int productId,
        CashBuyLimitType limitType,
        ResetType resetType,
        DateTimeOffset now) {
        if (limitType == CashBuyLimitType.None) {
            return 0;
        }
        long windowStart = WindowStartEpoch(resetType, now);
        int total = 0;
        foreach (CashBuyLimitRecord row in records) {
            if (row.ProductId == productId
                && row.PurchaseTime >= windowStart
                && MatchesScope(row, accountId, characterId, limitType)) {
                total += row.Count;
            }
        }
        return total;
    }

    public static IReadOnlyList<CashBuyLimitHistoryEntry> BuildHistory(
        IEnumerable<CashBuyLimitRecord> records,
        long accountId,
        long characterId,
        IReadOnlyDictionary<int, (CashBuyLimitType LimitType, ResetType ResetType)> productLimits,
        DateTimeOffset now) {
        if (productLimits.Count == 0) {
            return [];
        }

        var totals = new Dictionary<int, (CashBuyLimitType Type, int Count, List<long> Uids)>();
        var windowCache = new Dictionary<ResetType, long>();

        foreach (CashBuyLimitRecord row in records) {
            if (!productLimits.TryGetValue(row.ProductId, out (CashBuyLimitType LimitType, ResetType ResetType) limit)
                || limit.LimitType == CashBuyLimitType.None) {
                continue;
            }
            if (!MatchesScope(row, accountId, characterId, limit.LimitType)) {
                continue;
            }
            if (!windowCache.TryGetValue(limit.ResetType, out long windowStart)) {
                windowStart = WindowStartEpoch(limit.ResetType, now);
                windowCache[limit.ResetType] = windowStart;
            }
            if (row.PurchaseTime < windowStart || row.Count <= 0) {
                continue;
            }
            if (!totals.TryGetValue(row.ProductId, out (CashBuyLimitType Type, int Count, List<long> Uids) acc)) {
                acc = (limit.LimitType, 0, []);
            }
            acc.Count += row.Count;
            acc.Uids.Add(row.ItemUid);
            totals[row.ProductId] = acc;
        }

        if (totals.Count == 0) {
            return [];
        }

        return totals
            .OrderBy(pair => pair.Key)
            .Select(pair => new CashBuyLimitHistoryEntry(
                accountId,
                characterId,
                pair.Value.Type,
                pair.Key,
                pair.Value.Count,
                pair.Value.Uids))
            .ToList();
    }
}
