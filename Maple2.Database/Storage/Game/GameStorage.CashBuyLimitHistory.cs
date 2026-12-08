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
            // A plain read is current here: a purchase transaction (GameSession.PurchaseRows) locks the account row
            // (HoldsSession, FOR UPDATE) before its first non-locking read, so its REPEATABLE READ snapshot opens after any
            // earlier purchase of this account committed. A locking read here would gap-lock (AccountId, ProductId) and
            // deadlock two accounts' first buys.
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
