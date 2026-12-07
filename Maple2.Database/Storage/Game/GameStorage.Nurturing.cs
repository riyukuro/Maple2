using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Nurturing = Maple2.Database.Model.Nurturing;
using NurturingDaily = Maple2.Database.Model.NurturingDaily;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public Maple2.Model.Game.Nurturing? GetNurturing(long accountId, int interactObjectCode, FunctionCubeMetadata.NurturingData metadata) {
            Nurturing? result = Context.Nurturing.Find(accountId, interactObjectCode);
            return result is null ? null : new Maple2.Model.Game.Nurturing(result.Exp, result.ClaimedGiftForStage, result.PlayedBy, result.CreationTime, result.LastFeedTime, metadata);
        }

        public Maple2.Model.Game.Nurturing? CreateNurturing(long accountId, FunctionCubeMetadata.NurturingData metadata, int interactId) {
            var nurturing = new Nurturing {
                AccountId = accountId,
                InteractId = interactId,
                Exp = 0,
                ClaimedGiftForStage = 1,
                CreationTime = DateTime.Now,
                LastFeedTime = DateTime.Now,
                PlayedBy = [],
            };
            Context.Nurturing.Add(nurturing);
            if (!Context.TrySaveChanges()) {
                return null;
            }

            return new Maple2.Model.Game.Nurturing(nurturing.Exp, nurturing.ClaimedGiftForStage, nurturing.PlayedBy, nurturing.CreationTime, nurturing.LastFeedTime, metadata);
        }

        // The owner's stage gift claim: `apply` takes the stage on the pet as stored (false refuses: the stage is
        // claimed already, or the pet has not grown to it). Null when refused or not stored; else the stored pet.
        public Maple2.Model.Game.Nurturing? UpdateNurturing(long ownerId, InteractCube cube, Func<Maple2.Model.Game.Nurturing, bool> apply) {
            return StoreNurturing(ownerId, cube, apply, null);
        }

        // A feeding (`accountId` fed its own pet, `played` false) or a play with the pet of `ownerId`, made by `apply`
        // on the pet as stored (false refuses: the account played with it already), stored with the row of the daily
        // record for it. Null when refused or not stored; else the stored pet.
        public Maple2.Model.Game.Nurturing? RecordNurturing(long accountId, long ownerId, InteractCube cube, bool played,
                                                            Func<Maple2.Model.Game.Nurturing, bool> apply) {
            return StoreNurturing(ownerId, cube, apply, new NurturingDaily {
                AccountId = accountId,
                OwnerId = ownerId,
                ItemId = cube.Metadata.Id,
                Played = played,
            });
        }

        // A home is one instance per channel, so visitors and the owner on other channels use the same pet. Each wrote
        // the pet as its own read had it, so a later write put back the plays, growth or claimed stage of an earlier
        // one: a visitor whose play was lost played again for another drop and owner mail. The row is now read again
        // under its lock (the in-memory store of the tests has none) and the change made on it, in the caller's
        // transaction when it has one (a feeding's, with the feed's take), else in its own.
        // The lock and the read are one locking select: it reads the row as last committed. A plain read after the
        // lock read the transaction's snapshot, which a feeding's transaction took at its first read (the wallet,
        // the feed), before a play committed on another channel, so the feeding wrote that play away.
        private Maple2.Model.Game.Nurturing? StoreNurturing(long ownerId, InteractCube cube, Func<Maple2.Model.Game.Nurturing, bool> apply,
                                                            NurturingDaily? daily) {
            bool relational = Context.Database.IsRelational();
            IDbContextTransaction? own = relational && Context.Database.CurrentTransaction == null ? Context.Database.BeginTransaction() : null;
            try {
                Nurturing? row;
                if (relational) {
                    // A row this request tracks already would be returned as tracked, not as read.
                    if (Context.Nurturing.Local.FirstOrDefault(entry => entry.AccountId == ownerId && entry.InteractId == cube.Metadata.Id)
                        is { } tracked) {
                        Context.Entry(tracked).State = EntityState.Detached;
                    }
                    // AsEnumerable: the select runs as written (a composed LIMIT would wrap it).
                    row = Context.Nurturing.FromSqlRaw("SELECT * FROM `nurturing` WHERE `AccountId` = {0} AND `InteractId` = {1} FOR UPDATE",
                        ownerId, cube.Metadata.Id).AsEnumerable().FirstOrDefault();
                } else {
                    row = Context.Nurturing.Find(ownerId, cube.Metadata.Id);
                }
                if (row is null) {
                    return null;
                }
                var stored = new Maple2.Model.Game.Nurturing(row.Exp, row.ClaimedGiftForStage, row.PlayedBy, row.CreationTime, row.LastFeedTime,
                    cube.Metadata.Nurturing);
                if (!apply(stored)) {
                    return null;
                }
                row.Exp = stored.Exp;
                row.ClaimedGiftForStage = stored.ClaimedGiftForStage;
                row.PlayedBy = stored.PlayedBy.ToArray();
                row.LastFeedTime = stored.LastFeedTime.DateTime;
                Context.Nurturing.Update(row);
                if (daily is not null) {
                    Context.NurturingDaily.Add(daily);
                }
                if (!Context.TrySaveChanges()) {
                    // The write left pending would be written by this request's next save.
                    Context.ChangeTracker.Clear();
                    return null;
                }
                own?.Commit();
                return stored;
            } finally {
                own?.Dispose();
            }
        }

        // How often the account fed its pets (`played` false) or played with the pets of others since the daily
        // reset. The client counts the same lists (MyPC, mypc.cpp:3978 and 3985).
        public int CountNurturingDaily(long accountId, bool played) {
            return Context.NurturingDaily.Count(row => row.AccountId == accountId && row.Played == played);
        }

        // The daily record of the account, oldest first, one entry per feeding or play, each with the uid of the
        // pet's placed cube (the lowest uid when the item is placed more than once, 0 when none is placed). Two
        // queries: the account's rows, then the cubes of all their pets at once.
        public IList<NurturingRecord> GetNurturingDaily(long accountId, bool played) {
            var rows = Context.NurturingDaily
                .Where(row => row.AccountId == accountId && row.Played == played)
                .OrderBy(row => row.Id)
                .Select(row => new { row.OwnerId, row.ItemId })
                .ToList();
            if (rows.Count == 0) {
                return [];
            }

            List<long> owners = rows.Select(row => row.OwnerId).Distinct().ToList();
            List<int> items = rows.Select(row => row.ItemId).Distinct().ToList();
            var cubes = Context.UgcMap.Where(map => owners.Contains(map.OwnerId))
                .Join(Context.UgcMapCube, ugcMap => ugcMap.Id, cube => cube.UgcMapId, (ugcMap, cube) => new { ugcMap.OwnerId, cube.ItemId, cube.Id })
                .Where(cube => items.Contains(cube.ItemId))
                .ToList();
            var lowest = new Dictionary<(long, int), long>();
            foreach (var cube in cubes) {
                (long, int) key = (cube.OwnerId, cube.ItemId);
                if (!lowest.TryGetValue(key, out long id) || cube.Id < id) {
                    lowest[key] = cube.Id;
                }
            }

            return rows.Select(row => new NurturingRecord(row.OwnerId, row.ItemId, lowest.GetValueOrDefault((row.OwnerId, row.ItemId)))).ToList();
        }
    }
}
