using Maple2.Database.Model;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        // The stored counts of the limited Meret Market products: the account's, the character's and the stocks'.
        public IReadOnlyList<MeretMarketBuys> GetMeretMarketBuys(long accountId, long characterId) {
            return Context.MeretMarketBuyCount.AsNoTracking()
                .Where(row => row.Owner == CashBuyLimitType.None
                              || (row.Owner == CashBuyLimitType.Account && row.OwnerId == accountId)
                              || (row.Owner == CashBuyLimitType.Character && row.OwnerId == characterId))
                .Select(row => new MeretMarketBuys(row.Owner, row.MarketId, row.Count, row.LastBuy))
                .ToList();
        }

        // Takes one from each count inside a purchase's store. False when one is at its limit (`full` names it): the
        // caller's store then keeps nothing. Each count is raised before it is compared, in one statement that holds
        // its row until the store ends, so of two buys at the same moment the second one waits and sees the first.
        // now: the time the takes' windows are from. LastBuy never goes back: a buy checked before a reset and stored
        // after one of the new window would start the new count again.
        public bool TakeMeretMarketBuys(IReadOnlyList<MeretMarketTake> takes, long now, out MeretMarketTake? full) {
            full = null;
            if (!Context.Database.IsRelational()) {
                return TakeInMemory(takes, now, out full);
            }
            foreach (MeretMarketTake take in takes) {
                byte owner = (byte) take.Owner;
                // `Count` is set first: MySQL takes the assignments from left to right, so it still sees the old LastBuy.
                Context.Database.ExecuteSqlRaw(
                    "INSERT INTO `meret-market-buy-count` (`Owner`, `OwnerId`, `MarketId`, `Count`, `LastBuy`) VALUES ({0}, {1}, {2}, 1, {3}) "
                    + "ON DUPLICATE KEY UPDATE `Count` = IF(`LastBuy` < {4}, 1, `Count` + 1), `LastBuy` = GREATEST(`LastBuy`, {3})",
                    owner, take.OwnerId, take.MarketId, now, take.WindowStart);
                int count = Context.MeretMarketBuyCount.AsNoTracking()
                    .Where(row => row.Owner == take.Owner && row.OwnerId == take.OwnerId && row.MarketId == take.MarketId)
                    .Select(row => row.Count)
                    .Single();
                if (count > take.Limit) {
                    full = take;
                    return false;
                }
            }
            return true;
        }

        // The store without transactions (tests): every count is compared before one is written.
        private bool TakeInMemory(IReadOnlyList<MeretMarketTake> takes, long now, out MeretMarketTake? full) {
            full = null;
            var raise = new List<(MeretMarketBuyCount Row, int Count)>();
            foreach (MeretMarketTake take in takes) {
                MeretMarketBuyCount? row = Context.MeretMarketBuyCount.AsTracking()
                    .FirstOrDefault(row => row.Owner == take.Owner && row.OwnerId == take.OwnerId && row.MarketId == take.MarketId);
                int count = row == null || row.LastBuy < take.WindowStart ? 0 : row.Count;
                if (count >= take.Limit) {
                    full = take;
                    return false;
                }
                raise.Add((row ?? new MeretMarketBuyCount { Owner = take.Owner, OwnerId = take.OwnerId, MarketId = take.MarketId }, count + 1));
            }
            foreach ((MeretMarketBuyCount row, int count) in raise) {
                row.Count = count;
                row.LastBuy = Math.Max(row.LastBuy, now);
                if (Context.Entry(row).State == EntityState.Detached) {
                    Context.MeretMarketBuyCount.Add(row);
                }
            }
            return SaveChanges();
        }
    }
}
