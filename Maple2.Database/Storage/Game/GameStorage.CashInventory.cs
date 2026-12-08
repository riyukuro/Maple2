using Maple2.Database.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using CashInventoryItem = Maple2.Model.Game.CashInventoryItem;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public CashInventoryItem? CreateCashInventoryItem(CashInventoryItem item) {
            Model.CashInventoryItem model = item;
            Context.CashInventory.Add(model);
            if (!Context.TrySaveChanges()) {
                Logger.LogError("Failed to create cash inventory item {ProductId} for AccountId={AccountId}", item.ProductId, item.AccountId);
                return null;
            }
            return model;
        }

        // Newest first (Id descending), matching the cash shop inventory page order so newly bought items land on page 1.
        public IReadOnlyList<CashInventoryItem> GetCashInventoryPage(long accountId, int page, int pageSize) {
            if (page < 1 || pageSize < 1) {
                return [];
            }
            return Context.CashInventory.AsNoTracking()
                .Where(row => row.AccountId == accountId)
                .OrderByDescending(row => row.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .AsEnumerable()
                .Select<Model.CashInventoryItem, CashInventoryItem>(row => row)
                .ToList();
        }

        public CashInventoryItem? GetCashInventoryItem(long accountId, int serial, int subId) {
            Model.CashInventoryItem? row = Context.CashInventory.AsNoTracking()
                .FirstOrDefault(item => item.AccountId == accountId && item.Id == serial && item.SubId == subId);
            return row;
        }

        // Consumes count units of an account's cash inventory row (removing the row when quantity reaches 0).
        // Locks the row with FOR UPDATE on relational providers so concurrent partial consumes serialize.
        // validate returns 0 when allowed or a caller-defined refusal code. errorCode is -1 when missing, -2 when quantity < count.
        public bool TryConsumeCashInventoryItem(long accountId, int serial, int subId, int count,
            Func<CashInventoryItem, int>? validate,
            out CashInventoryItem? consumed, out int errorCode) {
            consumed = null;
            errorCode = 0;

            using IDbContextTransaction? transaction = Context.Database.CurrentTransaction == null ? Context.Database.BeginTransaction() : null;
            if (Context.Database.IsRelational()) {
                Context.Database.ExecuteSqlRaw(
                    "SELECT `Id` FROM `cash-inventory` WHERE `AccountId` = {0} AND `Id` = {1} AND `SubId` = {2} FOR UPDATE",
                    accountId, serial, subId);
            }

            Model.CashInventoryItem? entity = Context.CashInventory.AsTracking()
                .FirstOrDefault(item => item.AccountId == accountId && item.Id == serial && item.SubId == subId);
            if (entity == null) {
                errorCode = -1;
                return false;
            }

            CashInventoryItem snapshot = entity;
            if (validate != null) {
                int refused = validate(snapshot);
                if (refused != 0) {
                    errorCode = refused;
                    return false;
                }
            }

            if (count <= 0 || count > entity.Quantity) {
                errorCode = -2;
                return false;
            }

            if (count == entity.Quantity) {
                Context.CashInventory.Remove(entity);
            } else {
                entity.Quantity -= count;
            }

            if (!Context.TrySaveChanges()) {
                Logger.LogError("Failed to consume cash inventory item Serial={Serial} SubId={SubId} AccountId={AccountId}", serial, subId, accountId);
                return false;
            }

            transaction?.Commit();
            consumed = snapshot;
            return true;
        }

        public bool AcceptCashGift(long accountId, int serial, int subId) {
            Model.CashInventoryItem? entity = Context.CashInventory.AsTracking()
                .FirstOrDefault(item => item.AccountId == accountId && item.Id == serial && item.SubId == subId && item.SenderName != string.Empty);
            if (entity == null || entity.GiftAccepted) {
                return false;
            }
            entity.GiftAccepted = true;
            if (!Context.TrySaveChanges()) {
                Logger.LogError("Failed to accept cash gift Serial={Serial} SubId={SubId} AccountId={AccountId}", serial, subId, accountId);
                return false;
            }
            return true;
        }
    }
}
