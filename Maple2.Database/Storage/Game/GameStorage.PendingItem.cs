using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public List<PendingItemResult> GetPendingItemResults(long characterId) {
            return Context.PendingItemResult.AsNoTracking()
                .Where(row => row.CharacterId == characterId)
                .ToList()
                .Select(row => new PendingItemResult(row.Kind, row.ItemUid, row.ItemId, row.Rarity,
                    new ItemStats.Option(row.BasicOption, row.SpecialOption), row.CrystalId))
                .ToList();
        }

        // Writes the result a window waits with, in place of the one it had, or none (null). Callers hold the account
        // lock.
        public bool SavePendingItemResult(long characterId, PendingItemKind kind, PendingItemResult? result) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            bool stored = Context.PendingItemResult.AsNoTracking().Any(row => row.CharacterId == characterId && row.Kind == kind);
            if (result == null && !stored) {
                return true;
            }
            var row = new Model.PendingItemResult {
                CharacterId = characterId,
                Kind = kind,
                ItemUid = result?.ItemUid ?? 0,
                ItemId = result?.ItemId ?? 0,
                Rarity = result?.Rarity ?? 0,
                CrystalId = result?.CrystalId ?? 0,
                BasicOption = result?.Option.Basic ?? [],
                SpecialOption = result?.Option.Special ?? [],
            };
            if (result == null) {
                Context.PendingItemResult.Remove(row);
            } else if (stored) {
                Context.PendingItemResult.Update(row);
            } else {
                Context.PendingItemResult.Add(row);
            }
            return Context.TrySaveChanges();
        }

        // Removes the row and says whether it was this call that did: of two transactions that take the same row, one is
        // answered false, once the other has ended. uid: only a row of that uid (the mesos of a price). counted: also a
        // row the World has counted (CountPendingDonation), which no give-back may take.
        public bool TakePendingItemResult(long characterId, PendingItemKind kind, long? uid = null, bool counted = false) {
            IQueryable<Model.PendingItemResult> rows = Context.PendingItemResult.Where(row => row.CharacterId == characterId && row.Kind == kind);
            if (uid != null) {
                rows = rows.Where(row => row.ItemUid == uid);
            }
            if (!counted) {
                rows = rows.Where(row => row.ItemId == 0);
            }
            if (Context.Database.IsRelational()) {
                return rows.ExecuteDelete() == 1;
            }
            Model.PendingItemResult? found = rows.AsTracking().FirstOrDefault();
            if (found == null) {
                return false;
            }
            Context.PendingItemResult.Remove(found);
            return Context.TrySaveChanges();
        }

        // Writes on the row of a donation's mesos how many donations the World counted for them, and says whether it was
        // there: the mesos are the fund's then, and the row stays until the donor has the reward.
        public bool CountPendingDonation(long characterId, long mesos, int count) {
            IQueryable<Model.PendingItemResult> rows = Context.PendingItemResult.Where(row => row.CharacterId == characterId
                && row.Kind == PendingItemKind.GuildDonation && row.ItemUid == mesos && row.ItemId == 0);
            if (Context.Database.IsRelational()) {
                return rows.ExecuteUpdate(update => update.SetProperty(row => row.ItemId, count)) == 1;
            }
            Model.PendingItemResult? found = rows.AsTracking().FirstOrDefault();
            if (found == null) {
                return false;
            }
            found.ItemId = count;
            return Context.TrySaveChanges();
        }
    }
}
