using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public CashBuyLimitRecord? CreateCashBuyLimitRecord(CashBuyLimitRecord record) {
            Model.CashBuyLimitHistory model = record;
            Context.CashBuyLimitHistory.Add(model);
            if (!Context.TrySaveChanges()) {
                Logger.LogError("Failed to create cash buy-limit record ProductId={ProductId} AccountId={AccountId}", record.ProductId, record.AccountId);
                return null;
            }
            return model;
        }

        public IReadOnlyList<CashBuyLimitRecord> GetCashBuyLimitRecords(long accountId) {
            return Context.CashBuyLimitHistory.AsNoTracking()
                .Where(row => row.AccountId == accountId)
                .OrderBy(row => row.Id)
                .AsEnumerable()
                .Select<Model.CashBuyLimitHistory, CashBuyLimitRecord>(row => row)
                .ToList();
        }

        public int GetCashBuyLimitCount(long accountId, long characterId, CashBuyLimitType limitType, int productId, long windowStartEpoch) {
            if (limitType == CashBuyLimitType.None) {
                return 0;
            }
            byte typeByte = (byte) limitType;
            if (Context.Database.IsRelational() && Context.Database.CurrentTransaction != null) {
                // Inside a purchase transaction (TrySavePurchase) the count is a locking read: on MySQL InnoDB
                // REPEATABLE READ a plain SELECT reads the transaction's snapshot, which can be older than another
                // session's committed buy of the same product (two buys whose World account lock was not taken), and
                // both would pass the limit. FOR UPDATE reads the latest committed rows and holds them (and the index
                // gap) until this transaction ends, so the second buy waits and then counts the first. The rows are
                // filtered after the read so the statement is not composed into a derived table (MySQL refuses
                // FOR UPDATE there). Lock order is account (SaveCurrency) then these rows, as in every purchase.
                return Context.CashBuyLimitHistory
                    .FromSqlRaw(
                        "SELECT `Id`, `AccountId`, `CharacterId`, `LimitType`, `ProductId`, `Count`, `ItemUid`, `PurchaseTime` " +
                        "FROM `cash-buy-limit-history` WHERE `AccountId` = {0} AND `ProductId` = {1} FOR UPDATE",
                        accountId, productId)
                    .AsNoTracking()
                    .AsEnumerable()
                    .Where(row => row.LimitType == typeByte
                        && row.PurchaseTime >= windowStartEpoch
                        && (limitType != CashBuyLimitType.Character || row.CharacterId == characterId))
                    .Sum(row => row.Count);
            }
            IQueryable<Model.CashBuyLimitHistory> query = Context.CashBuyLimitHistory.AsNoTracking()
                .Where(row => row.AccountId == accountId
                    && row.ProductId == productId
                    && row.LimitType == typeByte
                    && row.PurchaseTime >= windowStartEpoch);
            if (limitType == CashBuyLimitType.Character) {
                query = query.Where(row => row.CharacterId == characterId);
            }
            return query.Sum(row => (int?) row.Count) ?? 0;
        }

        // Decrements or removes the buy-limit row associated with a refunded cash inventory item.
        // Returns true when no matching row exists (e.g. a non-limited product).
        public bool ReleaseCashBuyLimitRecord(long accountId, long itemUid, int count) {
            if (count <= 0) {
                return true;
            }
            Model.CashBuyLimitHistory? entity = Context.CashBuyLimitHistory.AsTracking()
                .FirstOrDefault(row => row.AccountId == accountId && row.ItemUid == itemUid);
            if (entity == null) {
                return true;
            }
            if (count >= entity.Count) {
                Context.CashBuyLimitHistory.Remove(entity);
            } else {
                entity.Count -= count;
            }
            if (!Context.TrySaveChanges()) {
                Logger.LogError("Failed to release cash buy-limit record ItemUid={ItemUid} AccountId={AccountId}", itemUid, accountId);
                return false;
            }
            return true;
        }
    }
}
