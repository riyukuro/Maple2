using System.Data;
using System.Data.Common;
using System.Text;
using Maple2.Database.Extensions;
using Maple2.Database.Model;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Z.EntityFramework.Plus;
using Home = Maple2.Model.Game.Home;
using InteractCube = Maple2.Model.Game.InteractCube;
using HomeLayout = Maple2.Model.Game.HomeLayout;
using CubeNoticeSettings = Maple2.Model.Game.CubeNoticeSettings;
using CubePortalSettings = Maple2.Model.Game.CubePortalSettings;
using Maid = Maple2.Model.Game.Maid;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public IList<Plot> LoadPlotsForMap(int mapId, long ownerId = -1) {
            IQueryable<UgcMap> query;
            if (ownerId >= 0) {
                query = Context.UgcMap.Include(map => map.Cubes)
                    .Where(map => map.MapId == mapId && map.OwnerId == ownerId);
            } else {
                query = Context.UgcMap.Include(map => map.Cubes)
                    .Where(map => map.MapId == mapId && map.MapId != Constant.DefaultHomeMapId);
            }

            return query.AsEnumerable()
                .ToList() // ToList before Select so 'This MySqlConnection is already in use.' exception doesn't occur.
                .Select(ToPlot)
                .Where(plot => plot != null)
                .ToList()!;
        }

        public IList<PlotCube> LoadCubesForOwner(long ownerId) {
            List<PlotCube> plotCubes = Context.UgcMap.Where(map => map.OwnerId == ownerId)
                .Join(Context.UgcMapCube, ugcMap => ugcMap.Id, cube => cube.UgcMapId, (ugcMap, cube) => cube)
                .AsEnumerable()
                .Select(ToPlotCube)
                .Where(cube => cube != null)
                .ToList()!;
            foreach (PlotCube cube in plotCubes) {
                if (cube.Interact?.Metadata.Nurturing is null) continue;

                cube.Interact!.Nurturing = GetNurturing(ownerId, cube.Interact.Metadata.Id, cube.Interact.Metadata.Nurturing);
            }

            return plotCubes;
        }

        // The row with the plot's id is that plot's own row. Another one is refused: the write would change a stranger's plot.
        private bool IsPlotRow(UgcMap row, PlotInfo plot) {
            if (row.MapId == plot.MapId && row.Number == plot.Number && row.ApartmentNumber == plot.ApartmentNumber) {
                return true;
            }
            Logger.LogError("Plot {PlotId} is map {MapId} number {Number} apartment {Apartment}, its row is map {RowMapId} number {RowNumber} apartment {RowApartment}",
                plot.Id, plot.MapId, plot.Number, plot.ApartmentNumber, row.MapId, row.Number, row.ApartmentNumber);
            return false;
        }

        // Buys an outdoor plot that has no owner and is past its expiry. On a relational DB the claim is one
        // conditional update (owner 0, expired) in a transaction with the deletes of the old cubes and their maids,
        // so a second buyer of the same plot (another channel) updates no row and gets null. Null on any failure,
        // also on a database error; nothing is written then (the caller refunds the cost). Inside a transaction the
        // caller began (a purchase stored with its cost) the writes are that transaction's, and its commit stores them.
        public PlotInfo? BuyPlot(string characterName, long ownerId, PlotInfo plot, TimeSpan days) {
            try {
                bool relational = Context.Database.IsRelational();
                using IDbContextTransaction? transaction = relational && Context.Database.CurrentTransaction == null
                    ? Context.Database.BeginTransaction(IsolationLevel.ReadCommitted)
                    : null;
                UgcMap? ugcMap = Context.UgcMap.AsNoTracking().FirstOrDefault(map => map.Id == plot.Id && !map.Indoor);
                if (ugcMap == null) {
                    return null;
                }

                if (!IsPlotRow(ugcMap, plot)) {
                    return null;
                }
                DateTimeOffset now = DateTimeOffset.Now;
                if (ugcMap.OwnerId != 0 || ugcMap.ExpiryTime >= now) {
                    return null;
                }

                long id = ugcMap.Id;
                DateTimeOffset expiry = DateTimeOffset.UtcNow + days;
                ugcMap.OwnerId = ownerId;
                ugcMap.ExpiryTime = expiry;
                ugcMap.Name = characterName;
                // Made before anything is written, with no fixup save: a plot without metadata is refused with nothing
                // changed.
                PlotInfo? result = ToPlotInfo(ugcMap, fix: false);
                if (result == null) {
                    return null;
                }
                if (relational) {
                    int claimed = Context.UgcMap
                        .Where(map => map.Id == id && !map.Indoor && map.OwnerId == 0 && map.ExpiryTime < now)
                        .ExecuteUpdate(update => update
                            .SetProperty(map => map.OwnerId, ownerId)
                            .SetProperty(map => map.ExpiryTime, expiry)
                            .SetProperty(map => map.Name, characterName));
                    if (claimed != 1) {
                        return null; // bought (or changed) meanwhile
                    }
                    DeletePlotCubes(id);
                    if (transaction != null && !CommitPlotWrite(transaction, "buy", id, ownerId, expiry)) {
                        return null;
                    }
                } else {
                    Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                    UgcMap model = Context.UgcMap.Single(map => map.Id == id);
                    model.OwnerId = ownerId;
                    model.ExpiryTime = expiry;
                    model.Name = characterName;
                    DeletePlotCubes(id);
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                }

                return result;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to buy plot {PlotId}", plot.Id);
                return null;
            }
        }

        // Extends a plot of plot.OwnerId that has not expired. On a relational DB it is one conditional update on the
        // owner and expiry that were read, so an extend that raced another change of the plot (another extend, a
        // forfeit, a new buyer) updates no row and gets null. Null on any failure; nothing is written then.
        public PlotInfo? ExtendPlot(PlotInfo plot, TimeSpan days) {
            try {
                UgcMap? model = Context.UgcMap.AsNoTracking().FirstOrDefault(map => map.Id == plot.Id);
                if (model == null || model.OwnerId != plot.OwnerId) {
                    return null;
                }

                if (!IsPlotRow(model, plot)) {
                    return null;
                }
                if (model.ExpiryTime < DateTimeOffset.Now) {
                    return null;
                }

                long id = model.Id;
                long ownerId = model.OwnerId;
                DateTimeOffset expiry = model.ExpiryTime;
                DateTimeOffset extended = expiry + days;
                model.ExpiryTime = extended;
                PlotInfo? result = ToPlotInfo(model, fix: false);
                if (result == null) {
                    return null;
                }
                if (Context.Database.IsRelational()) {
                    int updated = Context.UgcMap
                        .Where(map => map.Id == id && map.OwnerId == ownerId && map.ExpiryTime == expiry)
                        .ExecuteUpdate(update => update.SetProperty(map => map.ExpiryTime, extended));
                    if (updated != 1) {
                        return null;
                    }
                } else {
                    Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                    Context.UgcMap.Single(map => map.Id == id).ExpiryTime = extended;
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                }

                return result;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to extend plot {PlotId}", plot.Id);
                return null;
            }
        }

        // Gives up a plot of ownerId that has not expired, in one transaction on a relational DB (a conditional update on
        // the owner and expiry read). The cubes still on it are deleted with their maids: the caller gives them back
        // before (SaveCubes with returns). Null on any failure; nothing is written then. Inside a transaction the caller
        // began the writes are that transaction's, and its commit stores them.
        public PlotInfo? ForfeitPlot(long ownerId, PlotInfo plot) {
            try {
                bool relational = Context.Database.IsRelational();
                using IDbContextTransaction? transaction = relational && Context.Database.CurrentTransaction == null
                    ? Context.Database.BeginTransaction(IsolationLevel.ReadCommitted)
                    : null;
                UgcMap? model = Context.UgcMap.AsNoTracking().FirstOrDefault(map => map.Id == plot.Id);
                if (model == null || model.OwnerId != ownerId) {
                    return null;
                }

                if (!IsPlotRow(model, plot)) {
                    return null;
                }
                if (model.ExpiryTime < DateTimeOffset.Now) {
                    return null;
                }

                long id = model.Id;
                DateTimeOffset expiry = model.ExpiryTime;
                DateTimeOffset now = DateTimeOffset.UtcNow;
                model.OwnerId = 0;
                model.Name = string.Empty;
                model.ExpiryTime = now;
                PlotInfo? result = ToPlotInfo(model, fix: false);
                if (result == null) {
                    return null;
                }
                if (relational) {
                    int updated = Context.UgcMap
                        .Where(map => map.Id == id && map.OwnerId == ownerId && map.ExpiryTime == expiry)
                        .ExecuteUpdate(update => update
                            .SetProperty(map => map.OwnerId, 0L)
                            .SetProperty(map => map.Name, string.Empty)
                            .SetProperty(map => map.ExpiryTime, now));
                    if (updated != 1) {
                        return null;
                    }
                    DeletePlotCubes(id);
                    if (transaction != null && !CommitPlotWrite(transaction, "forfeit", id, ownerId, expiry)) {
                        return null;
                    }
                } else {
                    Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                    UgcMap tracked = Context.UgcMap.Single(map => map.Id == id);
                    tracked.OwnerId = 0;
                    tracked.Name = string.Empty;
                    tracked.ExpiryTime = now;
                    DeletePlotCubes(id);
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                }

                return result;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to forfeit plot {PlotId}", plot.Id);
                return null;
            }
        }

        // Takes back an expired outdoor plot of plot.OwnerId: the row is left without an owner (pending sale), its cubes
        // are deleted and go to the owner's furnishing storage as new rows (a stored stack is not raised: a game server
        // that holds the storage writes its own amounts back), and a maid cube's maid moves to its item's row, as on a
        // pickup. createItem makes the item of a cube's item id (null skips the cube). The cube of an unknown item goes to
        // the storage too, as a row the storage leaves off until the item is known. One transaction on a relational
        // DB, on the owner and expiry re-read: a plot extended or given up since it was listed, or a cube removed
        // meanwhile, writes nothing, and a later check takes the plot. False then and on any failure; nothing is
        // written then. The request tracks none of the plot's rows after it, so a later save on it (the next plot of
        // the same check) does not write a failed plot's changes.
        public bool ExpirePlot(PlotInfo plot, Func<int, Maple2.Model.Game.Item?> createItem) {
            try {
                return ExpirePlotRows(plot, createItem);
            } finally {
                Context.ChangeTracker.Clear();
            }
        }

        private bool ExpirePlotRows(PlotInfo plot, Func<int, Maple2.Model.Game.Item?> createItem) {
            try {
                using IDbContextTransaction? transaction = Context.Database.IsRelational()
                    ? Context.Database.BeginTransaction(IsolationLevel.ReadCommitted)
                    : null;
                UgcMap? model = Context.UgcMap.AsNoTracking().FirstOrDefault(map => map.Id == plot.Id);
                DateTimeOffset now = DateTimeOffset.UtcNow;
                if (model == null || model.Indoor || model.OwnerId <= 0 || model.OwnerId != plot.OwnerId
                    || model.ExpiryTime <= DateTimeOffset.MinValue || model.ExpiryTime > now) {
                    return false;
                }

                long id = model.Id;
                long ownerId = model.OwnerId;
                DateTimeOffset expiry = model.ExpiryTime;
                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                if (transaction != null) {
                    int updated = Context.UgcMap
                        .Where(map => map.Id == id && map.OwnerId == ownerId && map.ExpiryTime == expiry)
                        .ExecuteUpdate(update => update
                            .SetProperty(map => map.OwnerId, 0L)
                            .SetProperty(map => map.Name, string.Empty)
                            .SetProperty(map => map.ExpiryTime, now));
                    if (updated != 1) {
                        return false;
                    }
                } else {
                    UgcMap tracked = Context.UgcMap.Single(map => map.Id == id);
                    tracked.OwnerId = 0;
                    tracked.Name = string.Empty;
                    tracked.ExpiryTime = now;
                }

                // The cubes are removed as loaded: a cube deleted since (picked up) fails the save, so it is not
                // credited twice.
                List<UgcMapCube> cubes = Context.UgcMapCube.Where(cube => cube.UgcMapId == id).ToList();
                List<long> cubeIds = cubes.Select(cube => cube.Id).ToList();
                Dictionary<long, Model.Maid> maids = Context.Maid.Where(maid => cubeIds.Contains(maid.Id)).ToDictionary(maid => maid.Id);
                Context.UgcMapCube.RemoveRange(cubes);
                var returned = new List<Maple2.Model.Game.Item>();
                var maidItems = new List<(Model.Maid Maid, Maple2.Model.Game.Item Item)>();
                var maidRows = new List<(Model.Maid Maid, Model.Item Row)>();
                foreach (UgcMapCube cube in cubes) {
                    if (!game.itemMetadata.TryGet(cube.ItemId, out _)) {
                        // Its rarity is in the missing data: a row of 1 loads at the item's default (Item.LoadedRarity).
                        var unknown = new Model.Item {
                            ItemId = cube.ItemId,
                            Rarity = 1,
                            Group = ItemGroup.Furnishing,
                            OwnerId = ownerId,
                            Appearance = new ColorAppearance(default),
                            SubType = cube.Template == null ? null : new ItemUgc(cube.Template, new Maple2.Model.Game.ItemBlueprint()),
                        };
                        if (cube.ExpiryTime > 0) {
                            unknown.ExpiryTime = cube.ExpiryTime.FromEpochSeconds();
                        }
                        Context.Item.Add(unknown);
                        if (maids.Remove(cube.Id, out Model.Maid? kept)) {
                            maidRows.Add((kept, unknown));
                        }
                        Logger.LogWarning("Expired plot {PlotId}: cube {CubeId} of unknown item {ItemId} goes to the storage of {OwnerId}",
                            id, cube.Id, cube.ItemId, ownerId);
                        continue;
                    }
                    Maple2.Model.Game.Item? item = createItem(cube.ItemId);
                    if (item == null) {
                        Logger.LogWarning("Expired plot {PlotId}: cube {CubeId} item {ItemId} not returned (no item)", id, cube.Id, cube.ItemId);
                        if (maids.Remove(cube.Id, out Model.Maid? lost)) {
                            Context.Maid.Remove(lost);
                        }
                        continue;
                    }
                    // The cube's own expiry, as a pickup gives it back; a past fixed end date is none (ToPlotCube).
                    bool pastEnd = Maple2.Model.Game.Item.HoldsPastFixedEnd(cube.ExpiryTime, item.Metadata.Life.ExpirationTimestamp,
                        now.ToUnixTimeSeconds());
                    if (Maple2.Model.Game.Item.KeptExpiry(item.Metadata, pastEnd ? 0 : cube.ExpiryTime) is { } expiryTime) {
                        item.ExpiryTime = expiryTime;
                    }
                    // As FurnishingManager.AddStorage stacks them: by item, design and expiry, up to the slot size; a
                    // maid item keeps a row of its own.
                    bool maidItem = item.Metadata.Housing?.MaidId > 0;
                    Maple2.Model.Game.Item? stack = maidItem ? null : returned.FirstOrDefault(existing =>
                        MaidRules.CanJoin(existing, cube.ItemId, cube.Template?.Url, false) && existing.ExpiryTime == item.ExpiryTime &&
                        existing.Amount < item.Metadata.Property.SlotMax);
                    if (stack != null) {
                        stack.Amount++;
                        continue;
                    }
                    item.Amount = 1;
                    item.Group = ItemGroup.Furnishing;
                    if (cube.Template != null) {
                        item.Template = cube.Template;
                    }
                    returned.Add(item);
                    if (maids.Remove(cube.Id, out Model.Maid? maid)) {
                        if (maidItem) {
                            maidItems.Add((maid, item));
                        } else {
                            Context.Maid.Remove(maid);
                        }
                    }
                }
                var rows = new Dictionary<Maple2.Model.Game.Item, Model.Item>(ReferenceEqualityComparer.Instance);
                foreach (Maple2.Model.Game.Item item in returned) {
                    Model.Item row = item;
                    row.Id = 0;
                    row.OwnerId = ownerId;
                    Context.Item.Add(row);
                    rows[item] = row;
                }
                maidRows.AddRange(maidItems.Select(entry => (entry.Maid, rows[entry.Item])));

                if (!Context.TrySaveChanges()) {
                    return false;
                }
                // Each maid is re-keyed to its item's new row (as MoveMaid does on a pickup), in the same transaction.
                if (maidRows.Count > 0) {
                    foreach ((Model.Maid maid, Model.Item row) in maidRows) {
                        Model.Maid moved = (Maple2.Model.Game.Maid) maid!;
                        moved.Id = row.Id;
                        Context.Maid.Remove(maid);
                        Context.Maid.Add(moved);
                    }
                    if (!Context.TrySaveChanges()) {
                        return false;
                    }
                }
                return transaction == null || CommitPlotWrite(transaction, "expiry", id, ownerId, expiry);
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to expire plot {PlotId}", plot.Id);
                return false;
            }
        }

        // Commits a plot buy or forfeit. A commit that throws may still have been applied on the server (a lost
        // connection after the COMMIT was sent): the caller then treats it as failed (a buy refunds its cost), so the
        // ids are logged to trace a refund for a plot that was in fact written.
        private bool CommitPlotWrite(IDbContextTransaction transaction, string action, long plotId, long ownerId, DateTimeOffset expiry) {
            try {
                transaction.Commit();
                return true;
            } catch (Exception ex) {
                Logger.LogError(ex, "Plot {Action} commit outcome unknown: plot {PlotId}, owner {OwnerId}, expiry {Expiry}",
                    action, plotId, ownerId, expiry.ToUnixTimeSeconds());
                return false;
            }
        }

        // The plot that is due first, with the time it is due as its ExpiryTime: an owned plot at its expiry, one that
        // was given up (no owner) when its waiting time after that is over. Nothing is written.
        public PlotInfo? GetSoonestPlotFromExpire(TimeSpan ugcHomeSaleWaitingTime) {
            List<UgcMap> maps = Context.UgcMap.AsNoTracking()
                .Where(map => map.ExpiryTime > DateTimeOffset.MinValue && !map.Indoor)
                .ToList();
            foreach (UgcMap map in maps) {
                if (map.OwnerId == 0) {
                    map.ExpiryTime = map.ExpiryTime.Add(ugcHomeSaleWaitingTime);
                }
            }

            // A plot that is in no map any more is never due.
            return maps.Select(map => ToPlotInfo(map, fix: false)).Where(plot => plot != null).MinBy(plot => plot!.ExpiryTime);
        }

        public List<PlotInfo> GetPlotsToExpire() {
            // Get all plots with expiry time <= now and owner >= 0 (not unowned or pending).
            List<UgcMap> expired = Context.UgcMap
                .Where(map => map.OwnerId >= 0 && map.ExpiryTime <= DateTimeOffset.UtcNow && map.ExpiryTime > DateTimeOffset.MinValue && !map.Indoor)
                .ToList();

            return expired.Select(ToPlotInfo).Where(p => p != null).ToList()!;
        }

        public void SetPlotOpen(long plotId) {
            UgcMap? model = Context.UgcMap.Find(plotId);
            if (model == null) return;

            model.ExpiryTime = DateTimeOffset.MinValue;

            Context.UgcMap.Update(model);
            Context.TrySaveChanges();
        }

        public bool SaveHome(Home home) {
            Model.Home model = home;
            if (Copying) {
                AfterCommit(() => home.LastModified = model.LastModified.ToEpochSeconds());
            }
            return Step(() => {
                Context.Home.Update(model);
                if (!Context.TrySaveChanges()) {
                    return false;
                }

                if (!IsCopy) {
                    home.LastModified = model.LastModified.ToEpochSeconds();
                }
                return true;
            });
        }

        public bool SavePlotInfo(PlotInfo plotInfo) {
            (long id, long ownerId, int mapId, int number, int apartmentNumber, long expiryTime, string name) =
                (plotInfo.Id, plotInfo.OwnerId, plotInfo.MapId, plotInfo.Number, plotInfo.ApartmentNumber, plotInfo.ExpiryTime, plotInfo.Name);
            return Step(() => {
                UgcMap? model = Context.UgcMap.Find(id);
                if (model == null) {
                    return false;
                }

                model.OwnerId = ownerId;
                model.MapId = mapId;
                model.Number = number;
                model.ApartmentNumber = apartmentNumber;
                model.ExpiryTime = expiryTime.FromEpochSeconds();
                model.Name = name;
                Context.UgcMap.Update(model);

                return Context.TrySaveChanges();
            });
        }

        public bool SavePlotInfoName(long plotInfoId, string name) {
            UgcMap? model = Context.UgcMap.Find(plotInfoId);
            if (model == null) {
                return false;
            }

            model.Name = name;
            Context.UgcMap.Update(model);

            return Context.TrySaveChanges();
        }

        // Saves the plot's cubes: those given are added or updated, every other cube on the plot is deleted. A
        // mannequin among the deleted ones (an older instance of the home that does not hold a cube placed elsewhere)
        // gives its items back in the same transaction as the cube save, one system mail per item row: to the
        // character the item is bound to (if it still exists), else to characterId (the plot owner's character that
        // saves). mailed gets the (character, mail) of each mail, for the notice. Null when the save fails, also on a
        // database error such as a deadlock; nothing is written then.
        // With returns, the deleted cubes are given back: returns gets them (as read in the transaction, so a cube
        // another instance placed meanwhile is among them) and answers where they go (CubeReturn), which is written
        // with the delete; a null answer writes nothing.
        // A cube whose item is unknown is neither in the list nor could it be given back, so its row always stays.
        // With deletable, only the rows in it are deleted: a row written after the caller took its copy of the cubes
        // (a place made meanwhile) is kept. A given cube whose row is gone (removed meanwhile) is not written again
        // and is not among the results, also when the row goes between this read and the write (see SaveUpdates).
        // Inside a transaction of the caller (read committed, for the reads below) it is written there: the caller
        // commits it, or rolls back when the answer is null.
        public ICollection<PlotCube>? SaveCubes(PlotInfo plotInfo, IEnumerable<PlotCube> cubes, long characterId,
                                                List<(long CharacterId, long MailId)>? mailed = null,
                                                Func<IReadOnlyList<PlotCube>, CubeReturn?>? returns = null,
                                                IReadOnlySet<long>? deletable = null) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            var results = new List<UgcMapCube>();
            var mails = new List<(Model.Item Row, Model.Mail Mail)>();
            CubeReturn? back = null;
            var created = new List<Model.Item>();
            var moved = new List<Maid>();
            var returnMails = new List<Model.Mail>();
            // The existing item rows written here (stack joins, doll rows mailed): what item objects keep for them is
            // forgotten once the transaction has ended (GameStorage.ForgetRows), so their next save writes them.
            var written = new List<long>();
            var updated = new HashSet<long>();
            try {
                // Read committed: the doll rows are read after the cube deletes are written (the cube rows locked),
                // and see the put-ons and swaps other channels committed up to then, not a snapshot taken earlier.
                // The in-memory store has no transactions (the tests).
                using IDbContextTransaction? transaction = Context.Database.IsRelational() && !IsTransaction
                    ? Context.Database.BeginTransaction(IsolationLevel.ReadCommitted)
                    : null;
                var added = new List<UgcMapCube>();
                HashSet<long> rowIds = Context.UgcMapCube.Where(cube => cube.UgcMapId == plotInfo.Id).Select(cube => cube.Id).ToHashSet();
                foreach (PlotCube cube in cubes) {
                    UgcMapCube model = cube;
                    model.UgcMapId = plotInfo.Id;
                    if (model.Id < Constant.FurnishingBaseId && !rowIds.Contains(model.Id)) {
                        continue; // removed meanwhile: an update of a missing row would fail the whole save
                    }
                    if (model.Id >= Constant.FurnishingBaseId) {
                        model.Id = 0; // This needs to be auto-generated.
                        results.Add(model);
                        added.Add(model);
                    } else {
                        updated.Add(model.Id);
                        results.Add(model);
                        Context.UgcMapCube.Update(model);
                    }
                }
                if (updated.Count > 0 && !SaveUpdates()) {
                    return null;
                }
                foreach (UgcMapCube model in added) {
                    Context.UgcMapCube.Add(model);
                }
                var dropped = new List<long>();
                var droppedRows = new List<UgcMapCube>();
                // Listed first: MySQL has one open reader per connection.
                foreach (UgcMapCube cube in Context.UgcMapCube.Where(cube => cube.UgcMapId == plotInfo.Id).ToList()) {
                    if (!updated.Contains(cube.Id) && (deletable == null || deletable.Contains(cube.Id)) && game.itemMetadata.TryGet(cube.ItemId, out _)) {
                        Context.UgcMapCube.Remove(cube);
                        dropped.Add(cube.Id);
                        droppedRows.Add(cube);
                    }
                }
                if (returns != null && droppedRows.Count > 0) {
                    back = returns(droppedRows.Select(ToPlotCube).OfType<PlotCube>().ToList());
                    if (back == null) {
                        return null;
                    }
                }
                var keptMaids = new HashSet<long>(back == null ? [] : back.Joins.Select(join => join.MaidCubeId)
                    .Concat(back.NewStacks.Select(add => add.MaidCubeId))
                    .Concat(back.Mailed.Select(add => add.MaidCubeId))
                    .Where(id => id != 0));
                // A cube dropped here that does not go back to storage or by mail takes its maid with it.
                List<long> leaving = dropped.Where(id => !keptMaids.Contains(id)).ToList();
                if (leaving.Count > 0) {
                    Context.Maid.RemoveRange(Context.Maid.Where(maid => leaving.Contains(maid.Id)).ToList());
                }
                if (back != null) {
                    // Read together: Find below then takes them from the context, without a query for each stack.
                    List<long> joined = back.Joins.Select(join => join.Stack.Uid).ToList();
                    if (joined.Count > 1) {
                        Context.Item.Where(row => joined.Contains(row.Id)).Load();
                    }
                    foreach (CubeReturn.Join join in back.Joins) {
                        Model.Item? row = Context.Item.Find(join.Stack.Uid);
                        if (row == null || row.OwnerId != back.AccountId || row.Group != ItemGroup.Furnishing) {
                            Logger.LogError("Furnishing stack {Uid} of account {AccountId} is gone", join.Stack.Uid, back.AccountId);
                            return null;
                        }
                        written.Add(row.Id);
                        ForgetRows([row.Id]);
                        row.Amount = join.Amount;
                        if (join.ExpiryTime is { } expiryTime) {
                            row.ExpiryTime = expiryTime > 0 ? expiryTime.FromEpochSeconds() : default;
                        }
                    }
                    foreach (CubeReturn.Add add in back.NewStacks) {
                        Model.Item model = add.Item;
                        model.Id = 0;
                        model.OwnerId = back.AccountId;
                        model.Group = ItemGroup.Furnishing;
                        Context.Item.Add(model);
                        created.Add(model);
                    }
                    foreach (CubeReturn.Add _ in back.Mailed) {
                        Model.Mail mail = DollItemMail(back.CharacterId);
                        Context.Mail.Add(mail);
                        returnMails.Add(mail);
                    }
                }
                if (!Context.TrySaveChanges()) {
                    return null;
                }
                if (back != null && (back.Mailed.Count > 0 || keptMaids.Count > 0)) {
                    var mailedRows = new List<Model.Item>();
                    for (int i = 0; i < back.Mailed.Count; i++) {
                        Model.Item model = back.Mailed[i].Item;
                        model.Id = 0;
                        model.OwnerId = returnMails[i].Id;
                        model.Group = ItemGroup.Default;
                        model.Slot = -1;
                        Context.Item.Add(model);
                        mailedRows.Add(model);
                    }
                    // The mailed rows first, for their ids.
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                    var maidMoves = new List<(long CubeId, long ToUid, bool Stored)>();
                    maidMoves.AddRange(back.Joins.Where(join => join.MaidCubeId != 0).Select(join => (join.MaidCubeId, join.Stack.Uid, true)));
                    maidMoves.AddRange(back.NewStacks.Select((add, i) => (add.MaidCubeId, created[i].Id, true)).Where(move => move.MaidCubeId != 0));
                    maidMoves.AddRange(back.Mailed.Select((add, i) => (add.MaidCubeId, mailedRows[i].Id, false)).Where(move => move.MaidCubeId != 0));
                    // Cube ids and item ids are counted apart, so an item may take the id of a moved cube: every
                    // moved maid leaves its cube first, then each target must be free.
                    var moving = new List<(Model.Maid Model, long ToUid, bool Stored)>();
                    foreach ((long cubeId, long toUid, bool stored) in maidMoves) {
                        Model.Maid? model = Context.Maid.Find(cubeId);
                        if (model == null) {
                            continue; // a maid item placed without a maid row
                        }
                        moving.Add((model, toUid, stored));
                    }
                    var freed = new HashSet<long>(moving.Select(move => move.Model.Id));
                    foreach ((Model.Maid model, long toUid, bool _) in moving) {
                        if (!freed.Contains(toUid) && Context.Maid.Find(toUid) != null) {
                            Logger.LogError("Item {Uid} already has a maid", toUid);
                            return null;
                        }
                    }
                    var rows = new List<(Model.Maid Row, bool Stored)>();
                    foreach ((Model.Maid model, long toUid, bool stored) in moving) {
                        Model.Maid row = (Maid) model!;
                        row.Id = toUid;
                        Context.Maid.Remove(model);
                        rows.Add((row, stored));
                    }
                    if (rows.Count > 0 && !Context.TrySaveChanges()) {
                        return null; // the removes first: a new row may take a removed row's key
                    }
                    foreach ((Model.Maid row, bool stored) in rows) {
                        Context.Maid.Add(row);
                        if (stored) {
                            moved.Add(row!);
                        }
                    }
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                }

                List<Model.Item> dollRows = dropped.Count == 0 ? [] : Context.Item.AsNoTracking()
                    .Where(row => dropped.Contains(row.OwnerId) && row.Group == ItemGroup.FittingDoll)
                    .ToList();
                if (dollRows.Count > 0) {
                    foreach (Model.Item row in dollRows) {
                        long bound = row.Transfer?.Binding?.CharacterId ?? 0;
                        if (bound != 0 && !Context.Character.Any(character => character.Id == bound)) {
                            bound = 0; // the bound character was deleted
                        }
                        Model.Mail mail = DollItemMail(bound != 0 ? bound : characterId);
                        Context.Mail.Add(mail);
                        mails.Add((row, mail));
                    }
                    // The mails first, for their ids; the transaction is rolled back when it is disposed uncommitted.
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                    foreach ((Model.Item row, Model.Mail mail) in mails) {
                        written.Add(row.Id);
                        ForgetRows([row.Id]);
                        if (!MoveDollRow(row, mail.Id)) {
                            Context.Mail.Remove(mail); // the row left the cube meanwhile: no empty mail
                        }
                    }
                    mails.RemoveAll(entry => Context.Entry(entry.Mail).State == EntityState.Deleted);
                    if (!Context.TrySaveChanges()) {
                        return null;
                    }
                }
                transaction?.Commit();
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to save the cubes of plot {PlotId}", plotInfo.Id);
                return null;
            } finally {
                ForgetRows(written);
                if (IsTransaction && written.Count > 0) {
                    AfterEnd(() => ForgetRows(written), () => ForgetRows(written));
                }
            }
            mailed?.AddRange(mails.Select(entry => (entry.Mail.ReceiverId, entry.Mail.Id)));
            if (back != null) {
                back.Created.AddRange(created.Select(ToItem).OfType<Maple2.Model.Game.Item>());
                back.MovedMaids.AddRange(moved);
                mailed?.AddRange(returnMails.Select(mail => (mail.ReceiverId, mail.Id)));
            }

            PlotCube[] plotCubes = results
                .Select(ToPlotCube)
                .Where(cube => cube != null)
                .ToArray()!;
            foreach (PlotCube cube in plotCubes) {
                if (cube.Interact?.Metadata.Nurturing is null) continue;

                cube.Interact!.Nurturing = GetNurturing(plotInfo.OwnerId, cube.Interact.Metadata.Id, cube.Interact.Metadata.Nurturing);
            }

            return plotCubes;

            // The updates are written first, on their own. A row removed after rowIds was read (a build helper's
            // remove on another thread, which writes its delete at once) makes its update find no row: that cube was
            // removed, so it leaves the save and the results, and the other updates are written again. Writing an
            // update again is harmless: MySQL rolls the failed write back to its save point, and the in-memory store
            // (the tests), which writes up to the failing row, gets the same values twice.
            bool SaveUpdates() {
                while (true) {
                    try {
                        Context.SaveChanges();
                        return true;
                    } catch (DbUpdateConcurrencyException ex) {
                        List<EntityEntry> gone = ex.Entries
                            .Where(entry => entry.Entity is UgcMapCube && entry.State == EntityState.Modified)
                            .ToList();
                        if (gone.Count == 0) {
                            Logger.LogError(ex, "Failed to save the cubes of plot {PlotId}", plotInfo.Id);
                            return false;
                        }
                        foreach (EntityEntry entry in gone) {
                            var model = (UgcMapCube) entry.Entity;
                            entry.State = EntityState.Detached;
                            updated.Remove(model.Id);
                            results.Remove(model);
                        }
                    }
                }
            }
        }

        // The system mail that gives back a mannequin's item (the same text as a take-off into a full bag).
        private Model.Mail DollItemMail(long characterId) {
            var mail = new Maple2.Model.Game.Mail {
                Type = MailType.System,
                ReceiverId = characterId,
                Content = "50000000", // id from string/en/systemmailcontentna.xml
            };
            mail.SetDefaultExpiry(game.serverTableMetadata.ConstantsTable.MailExpiryDays, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            Model.Mail model = mail;
            model.Id = 0;
            return model;
        }

        // Moves a mannequin's item row (read untracked) into mail mailId, only while it is still on its cube in the
        // doll group: another instance of the home may have taken it off first. On a relational DB it is one
        // conditional update in the caller's transaction; otherwise the row is changed with the caller's next save.
        private bool MoveDollRow(Model.Item row, long mailId) {
            long uid = row.Id;
            long cubeUid = row.OwnerId;
            if (Context.Database.IsRelational()) {
                return Context.Item
                    .Where(item => item.Id == uid && item.OwnerId == cubeUid && item.Group == ItemGroup.FittingDoll)
                    .ExecuteUpdate(update => update
                        .SetProperty(item => item.OwnerId, mailId)
                        .SetProperty(item => item.Group, ItemGroup.Default)
                        .SetProperty(item => item.Slot, (short) -1)) == 1;
            }
            row.OwnerId = mailId;
            row.Group = ItemGroup.Default;
            row.Slot = -1;
            Context.Item.Update(row);
            return true;
        }

        // Whether no cube row stands on these cells, asked before a place writes its own: another instance of the plot
        // may have built there since this one loaded it. The rows this instance is about to delete (StrayRows) do not
        // count, nor do those of unknown items (UnknownRows), which nobody sees there. Null when the database did not
        // answer. Call it first in the place's transaction: it locks the plot's row until the end of it, so two places
        // on one cell come one after the other, and the read sees the first.
        // current: for a transaction that may have read before (a purchase save), as in TakenCells: the rows are locked
        // and read as they are now.
        public bool? CellsFree(Plot plot, IReadOnlyCollection<Vector3B> cells, bool current = false) {
            try {
                if (Context.Database.IsRelational()) {
                    Context.Database.ExecuteSqlRaw("SELECT `Id` FROM `ugcmap` WHERE `Id` = {0} FOR UPDATE", plot.Id);
                }
                IQueryable<UgcMapCube> rows = Context.UgcMapCube.AsNoTracking().Where(cube => cube.UgcMapId == plot.Id);
                if (current && Context.Database.IsRelational()) {
                    rows = cells.Count == 1
                        ? Context.UgcMapCube.FromSqlRaw("SELECT * FROM `ugcmap-cube` WHERE `UgcMapId` = {0} AND `X` = {1} AND `Y` = {2} AND `Z` = {3} FOR UPDATE",
                            plot.Id, cells.First().X, cells.First().Y, cells.First().Z).AsNoTracking()
                        : Context.UgcMapCube.FromSqlRaw("SELECT * FROM `ugcmap-cube` WHERE `UgcMapId` = {0} FOR UPDATE", plot.Id).AsNoTracking();
                } else if (cells.Count == 1) {
                    Vector3B cell = cells.First();
                    rows = rows.Where(cube => cube.X == cell.X && cube.Y == cell.Y && cube.Z == cell.Z);
                }
                HashSet<Vector3B> wanted = cells.ToHashSet();
                return !(current ? rows.AsEnumerable() : rows.Select(cube => new UgcMapCube { Id = cube.Id, X = cube.X, Y = cube.Y, Z = cube.Z }).AsEnumerable())
                    .Any(cube => wanted.Contains(new Vector3B(cube.X, cube.Y, cube.Z)) && !plot.StrayRows.Contains(cube.Id) && !plot.UnknownRows.Contains(cube.Id));
            } catch (Exception e) {
                Logger.LogError(e, "Failed to read the cubes of plot {PlotId}", plot.Id);
                return null;
            }
        }

        // The cells of the plot that hold a cube row besides those of the cubes leaving, which the caller deletes next in
        // the same transaction (StrayRows and UnknownRows as in CellsFree). Null when the database did not answer. For a
        // transaction that may have read before (a purchase save): a plain read would then show the rows as they were at
        // its first read, so this one locks the rows and reads them as they are now.
        public HashSet<Vector3B>? TakenCells(Plot plot, IReadOnlyCollection<long> leaving) {
            try {
                IQueryable<UgcMapCube> rows = Context.UgcMapCube.Where(cube => cube.UgcMapId == plot.Id);
                if (Context.Database.IsRelational()) {
                    Context.Database.ExecuteSqlRaw("SELECT `Id` FROM `ugcmap` WHERE `Id` = {0} FOR UPDATE", plot.Id);
                    rows = Context.UgcMapCube.FromSqlRaw("SELECT * FROM `ugcmap-cube` WHERE `UgcMapId` = {0} FOR UPDATE", plot.Id);
                }
                HashSet<long> ignored = [.. leaving, .. plot.StrayRows, .. plot.UnknownRows];
                return rows.AsNoTracking()
                    .AsEnumerable()
                    .Where(cube => !ignored.Contains(cube.Id))
                    .Select(cube => new Vector3B(cube.X, cube.Y, cube.Z))
                    .ToHashSet();
            } catch (Exception e) {
                Logger.LogError(e, "Failed to read the cubes of plot {PlotId}", plot.Id);
                return null;
            }
        }

        public PlotCube? CreateCube(PlotInfo plotInfo, PlotCube cube) {
            try {
                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

                UgcMapCube model = cube;
                model.UgcMapId = plotInfo.Id;

                Context.UgcMapCube.Add(model);

                if (!Context.TrySaveChanges()) {
                    return null;
                }

                PlotCube? plotCube = ToPlotCube(model);
                if (plotCube?.Interact?.Metadata.Nurturing is not null) {
                    plotCube.Interact.Nurturing = GetNurturing(plotInfo.OwnerId, plotCube.Interact.Metadata.Id, plotCube.Interact.Metadata.Nurturing);
                }

                return plotCube;
            } catch (Exception e) {
                Logger.LogError(e, "Failed to create cube for plot {PlotId} with item {ItemId}", plotInfo.Id, cube.ItemId);
                return null;
            }
        }

        // CreateCube for many cubes in one save, in the given order; null when nothing was stored. The rows are not left
        // in the change tracker, so the caller's next saves do not look through them again.
        public List<PlotCube>? CreateCubes(PlotInfo plotInfo, IReadOnlyCollection<PlotCube> cubes) {
            try {
                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

                var models = new List<UgcMapCube>(cubes.Count);
                foreach (PlotCube cube in cubes) {
                    UgcMapCube model = cube;
                    model.UgcMapId = plotInfo.Id;
                    models.Add(model);
                }
                // Rows found again by their cell need a cell each, and an id the database gives.
                bool together = CanInsertTogether(models);
                if (!(together ? InsertCubes(plotInfo.Id, models) : AddCubes(models))) {
                    return null;
                }

                var created = new List<PlotCube>(models.Count);
                foreach (UgcMapCube model in models) {
                    if (ToPlotCube(model) is not { } plotCube) {
                        return null;
                    }
                    created.Add(plotCube);
                }
                return created;
            } catch (Exception e) {
                Logger.LogError(e, "Failed to create {Count} cubes for plot {PlotId}", cubes.Count, plotInfo.Id);
                return null;
            }
        }

        private bool CanInsertTogether<TRow>(List<TRow> models) where TRow : class, ICubeRow =>
            Context.Database.IsRelational() && models.Count > 1 && models.All(model => model.Id == 0)
            && models.DistinctBy(model => (model.X, model.Y, model.Z)).Count() == models.Count;

        private bool AddCubes(List<UgcMapCube> models) {
            Context.UgcMapCube.AddRange(models);
            if (!Context.TrySaveChanges()) {
                return false;
            }
            foreach (EntityEntry<UgcMapCube> entry in Context.ChangeTracker.Entries<UgcMapCube>().ToList()) {
                entry.State = EntityState.Detached;
            }
            return true;
        }

        // The rows in one INSERT: a save sends an INSERT and a read of its id for each row, most of the
        // time a full home's store held its field. The database gives the rows of one INSERT ids in a row, whatever
        // others insert meanwhile; the plot's rows with these ids are read back, and each model takes the id of the row
        // on its cell. When they are not the models' rows, one for one, no row stays.
        private bool InsertCubes(long plotId, List<UgcMapCube> models) {
            // What the save would have stored with the rows.
            return Context.TrySaveChanges() && AllOrNothing(() => InsertRows(plotId, nameof(UgcMapCube.UgcMapId), models));
        }

        // Runs store in a transaction of its own, or behind a savepoint of the caller's: when it answers false or throws,
        // nothing it wrote stays, and what the caller wrote before does.
        private bool AllOrNothing(Func<bool> store) {
            IDbContextTransaction? own = Context.Database.CurrentTransaction is null ? Context.Database.BeginTransaction() : null;
            IDbContextTransaction transaction = own ?? Context.Database.CurrentTransaction!;
            const string savepoint = "AllOrNothing";
            try {
                transaction.CreateSavepoint(savepoint);
                try {
                    if (!store()) {
                        transaction.RollbackToSavepoint(savepoint);
                        return false;
                    }
                } catch {
                    transaction.RollbackToSavepoint(savepoint);
                    throw;
                }
                transaction.ReleaseSavepoint(savepoint);
                own?.Commit();
                return true;
            } finally {
                own?.Dispose();
            }
        }

        // MySQL takes no statement over its max_allowed_packet (64 MB, MariaDB 16 MB). A cube's row has up to 7 KB when its
        // notice is full (1,024 characters, six bytes each in JSON and one more for the backslash), and a home 10,000 cubes.
        private const int MaxInsertRows = 2000;

        // The rows in one INSERT, a home over MaxInsertRows cubes in as few as it takes, in the open transaction. owner names
        // the property that holds ownerId, whose rows these are.
        private bool InsertRows<TRow>(long ownerId, string owner, List<TRow> models) where TRow : class, ICubeRow =>
            models.Chunk(MaxInsertRows).All(rows => InsertRowsAtOnce(ownerId, owner, rows));

        private bool InsertRowsAtOnce<TRow>(long ownerId, string owner, TRow[] models) where TRow : class, ICubeRow {
            DbTransaction transaction = Context.Database.CurrentTransaction!.GetDbTransaction();
            IEntityType type = Context.Model.FindEntityType(typeof(TRow))!;
            StoreObjectIdentifier table = StoreObjectIdentifier.Create(type, StoreObjectType.Table)!.Value;
            (string? Column, RelationalTypeMapping Mapping, bool Nullable, Func<TRow, object?> Value)[] columns = type.GetProperties()
                .Where(property => !property.IsPrimaryKey())
                .Select(property => (property.GetColumnName(table), property.GetRelationalTypeMapping(), property.IsNullable,
                    (Func<TRow, object?>) (model => property.PropertyInfo!.GetValue(model))))
                .ToArray();

            using DbCommand insert = transaction.Connection!.CreateCommand();
            insert.Transaction = transaction;
            var sql = new StringBuilder($"INSERT INTO `{table.Name}` ({string.Join(", ", columns.Select(column => $"`{column.Column}`"))}) VALUES ");
            foreach (TRow model in models) {
                sql.Append(insert.Parameters.Count == 0 ? "(" : ", (");
                for (int i = 0; i < columns.Length; i++) {
                    string name = $"@p{insert.Parameters.Count}";
                    sql.Append(i == 0 ? "" : ", ").Append(name);
                    insert.Parameters.Add(columns[i].Mapping.CreateParameter(insert, name, columns[i].Value(model), columns[i].Nullable));
                }
                sql.Append(')');
            }
            // The first id of this connection's INSERT.
            insert.CommandText = sql.Append("; SELECT CAST(LAST_INSERT_ID() AS SIGNED), CAST(@@auto_increment_increment AS SIGNED);").ToString();
            long first, last;
            using (DbDataReader ids = insert.ExecuteReader()) {
                if (!ids.Read()) {
                    return false;
                }
                first = ids.GetInt64(0);
                last = first + (models.Length - 1) * ids.GetInt64(1);
            }

            var rows = Context.Set<TRow>().AsNoTracking()
                .Where(row => EF.Property<long>(row, owner) == ownerId && row.Id >= first && row.Id <= last)
                .Select(row => new { row.Id, row.X, row.Y, row.Z })
                .ToList();
            Dictionary<(sbyte, sbyte, sbyte), TRow> cells = models.ToDictionary(model => (model.X, model.Y, model.Z));
            foreach (var row in rows) {
                if (!cells.Remove((row.X, row.Y, row.Z), out TRow? model)) {
                    Logger.LogError("A row of {Table} {OwnerId} was not one of those written", table.Name, ownerId);
                    return false;
                }
                model.Id = row.Id;
            }
            if (cells.Count > 0) {
                Logger.LogError("{Count} of the {Total} rows written to {Table} for {OwnerId} were not found again", cells.Count, models.Length, table.Name, ownerId);
            }
            return cells.Count == 0;
        }

        // Deletes the rows of these cubes; false when not every one of them was there (the caller rolls back). Maid
        // cubes are not for this one: DeleteCube takes their maid along.
        public bool DeleteCubes(IReadOnlyCollection<long> cubeIds) {
            try {
                if (Context.Database.IsRelational()) {
                    int deleted = 0;
                    foreach (long[] ids in cubeIds.Chunk(500)) {
                        deleted += Context.UgcMapCube.Where(cube => ids.Contains(cube.Id)).ExecuteDelete();
                    }
                    return deleted == cubeIds.Count;
                }
                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                List<UgcMapCube> rows = Context.UgcMapCube.Where(cube => cubeIds.Contains(cube.Id)).ToList();
                if (rows.Count != cubeIds.Count) {
                    return false;
                }
                Context.UgcMapCube.RemoveRange(rows);
                return Context.TrySaveChanges();
            } catch (Exception e) {
                Logger.LogError(e, "Failed to delete {Count} cubes", cubeIds.Count);
                return false;
            }
        }

        public bool CubeExists(long cubeId) => Context.UgcMapCube.AsNoTracking().Any(cube => cube.Id == cubeId);

        // CubeExists after a commit that threw. The read locks the row, so a transaction that still holds it (one whose
        // connection is ending) is waited for, up to lockWaitSeconds, and the answer is the one it left; a longer wait
        // throws. A plain read could say "not there" of a row whose commit lands a moment later.
        public bool CubeStored(long cubeId, int lockWaitSeconds) {
            if (!Context.Database.IsRelational()) {
                return CubeExists(cubeId);
            }
            return LockedRead(lockWaitSeconds, () => Context.Database
                .SqlQueryRaw<long>("SELECT `Id` AS `Value` FROM `ugcmap-cube` WHERE `Id` = {0} FOR UPDATE", cubeId)
                .ToList().Count > 0);
        }

        // Whether the plot's row has a name after a commit that threw (as CubeStored): a home is named by the store
        // that makes it.
        public bool PlotNamed(long plotId, int lockWaitSeconds) {
            if (!Context.Database.IsRelational()) {
                return Context.UgcMap.AsNoTracking().Any(map => map.Id == plotId && map.Name != "");
            }
            return LockedRead(lockWaitSeconds, () => Context.Database
                .SqlQueryRaw<string>("SELECT `Name` AS `Value` FROM `ugcmap` WHERE `Id` = {0} FOR UPDATE", plotId)
                .ToList().Any(name => name.Length > 0));
        }

        // Whether a saved layout's row is there after a commit that threw (as CubeStored).
        public bool HomeLayoutStored(long layoutUid, int lockWaitSeconds) {
            if (!Context.Database.IsRelational()) {
                return Context.HomeLayout.AsNoTracking().Any(layout => layout.Uid == layoutUid);
            }
            return LockedRead(lockWaitSeconds, () => Context.Database
                .SqlQueryRaw<long>("SELECT `Uid` AS `Value` FROM `home-layout` WHERE `Uid` = {0} FOR UPDATE", layoutUid)
                .ToList().Count > 0);
        }

        // The plot with the cubes the database holds, once no other transaction writes them (as CubeStored).
        public Plot? ReadPlotAgain(long plotId, int lockWaitSeconds) {
            Plot? Read() => ToPlot(Context.UgcMap.AsNoTracking().Include(map => map.Cubes).FirstOrDefault(map => map.Id == plotId));
            if (!Context.Database.IsRelational()) {
                return Read();
            }
            return LockedRead(lockWaitSeconds, () => {
                _ = Context.Database.SqlQueryRaw<long>("SELECT `Id` AS `Value` FROM `ugcmap-cube` WHERE `UgcMapId` = {0} FOR UPDATE", plotId).ToList();
                return Read();
            });
        }

        private T LockedRead<T>(int lockWaitSeconds, Func<T> read) {
            Context.Database.OpenConnection();
            try {
                Context.Database.ExecuteSqlRaw($"SET SESSION innodb_lock_wait_timeout = {lockWaitSeconds}");
                using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                T result = read();
                transaction.Commit();
                return result;
            } finally {
                Context.Database.CloseConnection();
            }
        }

        public bool DeleteCube(PlotCube cube) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            UgcMapCube? model = Context.UgcMapCube.Find(cube.Id);
            if (model == null) {
                return false;
            }

            Context.UgcMapCube.Remove(model);
            // The maid row of a maid cube goes with it, unless MoveMaid has moved it to the cube's storage item first.
            if (cube.Metadata.Housing?.MaidId > 0) {
                Model.Maid? maid = Context.Maid.Find(cube.Id);
                if (maid != null) {
                    Context.Maid.Remove(maid);
                }
            }
            return Context.TrySaveChanges();
        }

        // The maid keyed by uid: a placed cube's uid or a stored furnishing item's uid.
        public Maid? GetMaid(long uid) {
            return Context.Maid.Find(uid);
        }

        // Re-keys a maid from one uid to another (cube to storage item on pickup, item to cube on placement), keeping
        // its mood, affinity, contract, profile and running craft. Null when there is no maid at fromUid or toUid is
        // taken.
        public Maid? MoveMaid(long fromUid, long toUid) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            Model.Maid? model = Context.Maid.Find(fromUid);
            if (model == null || fromUid == toUid || Context.Maid.Find(toUid) != null) {
                return null;
            }
            Model.Maid moved = (Maid) model!;
            moved.Id = toUid;
            Context.Maid.Remove(model);
            Context.Maid.Add(moved);
            return Context.TrySaveChanges() ? moved : null;
        }

        // Removes the maid keyed by uid (a stored maid item deleted from the storage); false when there was none.
        public bool DeleteMaid(long uid) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            Model.Maid? model = Context.Maid.Find(uid);
            if (model == null) {
                return false;
            }
            Context.Maid.Remove(model);
            return Context.TrySaveChanges();
        }

        // Deletes a plot's cubes and their maids (the cubes do not go back to storage). The cube of an unknown item
        // keeps its row and its maid, as in a save (SaveCubes): it is on no field, so nobody gave it up, and its cell
        // is free (CellsFree). On a relational DB the rows go at once, in the caller's transaction; otherwise they are
        // removed with the caller's next save.
        private void DeletePlotCubes(long ugcMapId) {
            List<int> unknown = Context.UgcMapCube.Where(cube => cube.UgcMapId == ugcMapId).Select(cube => cube.ItemId).Distinct()
                .AsEnumerable()
                .Where(itemId => !game.itemMetadata.TryGet(itemId, out _))
                .ToList();
            if (unknown.Count > 0) {
                Logger.LogWarning("Plot {PlotId}: the cubes of unknown items {ItemIds} keep their rows", ugcMapId, string.Join(", ", unknown));
            }
            if (Context.Database.IsRelational()) {
                // One statement each, maids first (a maid row has the id of its cube).
                Context.Maid.Where(maid => Context.UgcMapCube.Any(cube => cube.Id == maid.Id && cube.UgcMapId == ugcMapId && !unknown.Contains(cube.ItemId)))
                    .ExecuteDelete();
                Context.UgcMapCube.Where(cube => cube.UgcMapId == ugcMapId && !unknown.Contains(cube.ItemId)).ExecuteDelete();
                return;
            }
            List<UgcMapCube> cubes = Context.UgcMapCube.Where(cube => cube.UgcMapId == ugcMapId && !unknown.Contains(cube.ItemId)).ToList();
            List<long> ids = cubes.Select(cube => cube.Id).ToList();
            Context.Maid.RemoveRange(Context.Maid.Where(maid => ids.Contains(maid.Id)).ToList());
            Context.UgcMapCube.RemoveRange(cubes);
        }

        // The maids of an account's homes (the owner list of UserMaid).
        public IList<Maid> GetMaids(long ownerId) {
            return Context.Maid.Where(maid => maid.OwnerId == ownerId)
                .AsEnumerable()
                .Select(maid => (Maid) maid!)
                .ToList();
        }

        // Writes the mood, affinity, talk times and profile of a maid; false when its row is gone. The running craft and
        // the contract end are written only by SetMaidCraft and SetMaidExpiry, which test the stored value first: the
        // copy of a maid another channel holds does not take back a contract that was paid for here.
        public bool SaveMaid(Maid maid) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            Model.Maid? model = Context.Maid.Find(maid.Uid);
            if (model == null) {
                return false;
            }
            model.Mood = maid.Mood;
            model.Level = maid.Level;
            model.Exp = maid.Exp;
            model.MoodTime = maid.MoodTime;
            model.AffinityTime = maid.AffinityTime;
            model.Profile = maid.Profile;
            return Context.TrySaveChanges();
        }

        // Writes the contract end (epoch seconds) of the maid keyed by uid only while the stored one is still expected,
        // as SetMaidCraft does for the craft. False when no row changed.
        public bool SetMaidExpiry(long uid, long expected, long until) {
            try {
                DateTime from = expected.FromEpochSeconds(), to = until.FromEpochSeconds();
                if (Context.Database.IsRelational()) {
                    return Context.Maid.Where(maid => maid.Id == uid && maid.ExpiryTime == from)
                        .ExecuteUpdate(update => update.SetProperty(maid => maid.ExpiryTime, to)) == 1;
                }
                // The in-memory database of the tests has no bulk update.
                Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
                Model.Maid? model = Context.Maid.Find(uid);
                if (model == null || model.ExpiryTime != from) {
                    return false;
                }
                model.ExpiryTime = to;
                return Context.TrySaveChanges();
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to set the contract end of maid {MaidUid}", uid);
                return false;
            }
        }

        // Writes the running craft of the maid keyed by uid (recipe 0: none) only while the stored craft is still the
        // expected one (recipe and start), in one update that tests the row. A maid's home can be open in several
        // channels, each with its own copy of the maid, so of two requests that change the same craft only one
        // changes the row. False when no row changed (another channel changed the craft, or the row is gone).
        public bool SetMaidCraft(long uid, int expectedRecipeId, long expectedStartTime, int recipeId, long startTime, int duration) {
            try {
                if (!Context.Database.IsRelational()) {
                    return SetMaidCraftTracked(uid, expectedRecipeId, expectedStartTime, recipeId, startTime, duration);
                }
                int rows = Context.Maid
                    .Where(maid => maid.Id == uid && maid.CraftRecipeId == expectedRecipeId && maid.CraftStartTime == expectedStartTime)
                    .ExecuteUpdate(update => update
                        .SetProperty(maid => maid.CraftRecipeId, recipeId)
                        .SetProperty(maid => maid.CraftStartTime, startTime)
                        .SetProperty(maid => maid.CraftDuration, duration));
                return rows == 1;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to set the craft of maid {MaidUid}", uid);
                return false;
            }
        }

        // The same test and write through the change tracker, for a provider without bulk updates (the in-memory
        // database of the tests, where nothing runs between the read and the save).
        private bool SetMaidCraftTracked(long uid, int expectedRecipeId, long expectedStartTime, int recipeId, long startTime, int duration) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            Model.Maid? model = Context.Maid.Find(uid);
            if (model == null || model.CraftRecipeId != expectedRecipeId || model.CraftStartTime != expectedStartTime) {
                return false;
            }
            model.CraftRecipeId = recipeId;
            model.CraftStartTime = startTime;
            model.CraftDuration = duration;
            return Context.TrySaveChanges();
        }

        // The stored craft (recipe, start, lead time) of the maid keyed by uid; null when its row is gone.
        public (int RecipeId, long StartTime, int Duration)? GetMaidCraft(long uid) {
            try {
                var craft = Context.Maid.AsNoTracking()
                    .Where(maid => maid.Id == uid)
                    .Select(maid => new { maid.CraftRecipeId, maid.CraftStartTime, maid.CraftDuration })
                    .FirstOrDefault();
                return craft == null ? null : (craft.CraftRecipeId, craft.CraftStartTime, craft.CraftDuration);
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to read the craft of maid {MaidUid}", uid);
                return null;
            }
        }

        // The maid of a placed cube; null when the cube row is gone or the save fails.
        public Maid? CreateMaid(Maid maid) {
            if (!Context.UgcMapCube.Any(cube => cube.Id == maid.Uid)) {
                return null;
            }
            Model.Maid model = maid;
            Context.Maid.Add(model);
            return Context.TrySaveChanges() ? model : null;
        }

        // Whether the plot (indoor or outdoor) holds any cube row.
        public bool HasCubes(long plotInfoId) {
            return Context.UgcMapCube.Any(cube => cube.UgcMapId == plotInfoId);
        }

        public HashSet<long> GetCubeIds(long plotInfoId) {
            return Context.UgcMapCube.Where(cube => cube.UgcMapId == plotInfoId).Select(cube => cube.Id).ToHashSet();
        }

        // The rotation of each cube row of the plot, by cube id.
        public Dictionary<long, float> GetCubeRotations(long plotInfoId) {
            return Context.UgcMapCube.Where(cube => cube.UgcMapId == plotInfoId).ToDictionary(cube => cube.Id, cube => cube.Rotation);
        }

        // The portal and notice settings in the rows of these cubes, by cube id; null for a setting the row does not have.
        public Dictionary<long, (CubePortalSettings? Portal, CubeNoticeSettings? Notice)> GetCubeSettings(ICollection<long> cubeIds) {
            return Context.UgcMapCube.Where(cube => cubeIds.Contains(cube.Id))
                .Select(cube => new { cube.Id, cube.Interact })
                .ToDictionary(cube => cube.Id, cube => ((CubePortalSettings?) cube.Interact?.PortalSettings, (CubeNoticeSettings?) cube.Interact?.NoticeSettings));
        }

        // Writes a cube's rotation to its row. False when the row is gone or cannot be read or written.
        public bool SetCubeRotation(long cubeId, float rotation) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            try {
                UgcMapCube? model = Context.UgcMapCube.Find(cubeId);
                if (model == null) {
                    return false;
                }
                model.Rotation = rotation;
                return Context.TrySaveChanges();
            } catch (Exception ex) {
                // The read of the row: TrySaveChanges answers for the write.
                Logger.LogError(ex, "Failed to read the row of cube {CubeId} to write its rotation", cubeId);
                return false;
            }
        }

        // Writes the interact part of a cube (its portal or notice settings) to its row. False when the row is gone or
        // cannot be read or written.
        public bool SetCubeSettings(PlotCube cube) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            try {
                UgcMapCube? model = Context.UgcMapCube.Find(cube.Id);
                if (model == null) {
                    return false;
                }
                model.Interact = cube.Interact;
                return Context.TrySaveChanges();
            } catch (Exception ex) {
                // The read of the row: TrySaveChanges answers for the write.
                Logger.LogError(ex, "Failed to read the row of cube {CubeId} to write its settings", cube.Id);
                return false;
            }
        }

        public PlotCube? GetCube(long cubeId) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            UgcMapCube? model = Context.UgcMapCube.Find(cubeId);
            if (model == null) {
                return null;
            }

            return ToPlotCube(model);
        }

        public bool InitUgcMap(IEnumerable<UgcMapMetadata> maps) {
            HashSet<(int MapId, int Number)> existing = Context.UgcMap
                .Select(m => new { m.MapId, m.Number })
                .AsEnumerable()
                .Select(m => (m.MapId, m.Number))
                .ToHashSet();

            foreach (UgcMapMetadata map in maps) {
                if (map.Id == Constant.DefaultHomeMapId) {
                    continue;
                }

                foreach (UgcMapGroup group in map.Plots.Values) {
                    if (existing.Contains((map.Id, group.Number))) {
                        continue;
                    }

                    Context.UgcMap.Add(new UgcMap {
                        MapId = map.Id,
                        Number = group.Number,
                        ApartmentNumber = group.ApartmentNumber,
                    });
                }
            }

            return Context.TrySaveChanges();
        }

        private Plot? ToPlot(UgcMap? ugcMap) {
            if (ugcMap == null || !game.mapMetadata.TryGetUgc(ugcMap.MapId, out UgcMapMetadata? metadata)) {
                return null;
            }

            if (!metadata.Plots.TryGetValue(ugcMap.Number, out UgcMapGroup? group)) {
                return null;
            }

            if (!ValidateAndFixHomeExpiryTime(ugcMap)) {
                return null;
            }

            var plot = new Plot(group) {
                Id = ugcMap.Id,
                OwnerId = ugcMap.OwnerId,
                MapId = ugcMap.MapId,
                Number = ugcMap.Number,
                ApartmentNumber = 0,
                Name = ugcMap.Name,
                ExpiryTime = ugcMap.ExpiryTime.ToUnixTimeSeconds(),
            };

            if (ugcMap.Cubes == null) return plot;

            // Two rows on one cell (two instances of the plot built on it): the oldest cube, the one with the lowest
            // id, stands there. The others are left off, and the owner gets them back on the next entry.
            foreach (UgcMapCube cube in ugcMap.Cubes.OrderBy(cube => cube.Id)) {
                PlotCube? plotCube = ToPlotCube(cube);
                if (plotCube == null) {
                    plot.UnknownRows.Add(cube.Id);
                    continue;
                }

                if (plotCube.Interact?.Metadata.Nurturing is not null) {
                    plotCube.Interact.Nurturing = GetNurturing(ugcMap.OwnerId, cube.Interact!.ObjectCode, plotCube.Interact.Metadata.Nurturing);
                }

                if (!plot.Cubes.TryAdd(plotCube.Position, plotCube)) {
                    Logger.LogWarning("Plot {PlotId}: cube {CubeId} (item {ItemId}) left off, cube {KeptId} (item {KeptItemId}) is at {Position} too",
                        plot.Id, plotCube.Id, plotCube.ItemId, plot.Cubes[plotCube.Position].Id, plot.Cubes[plotCube.Position].ItemId, plotCube.Position);
                    plot.LeftOut.Add(plotCube);
                }
            }

            if (plot.UnknownRows.Count > 0) {
                Logger.LogWarning("Plot {PlotId}: {Count} cubes left off, their items are unknown: {ItemIds}", plot.Id, plot.UnknownRows.Count,
                    string.Join(", ", ugcMap.Cubes.Where(cube => plot.UnknownRows.Contains(cube.Id)).Select(cube => cube.ItemId).Distinct().Order()));
            }

            plot.MarkCubesChanged();
            return plot;
        }

        private PlotInfo? ToPlotInfo(UgcMap? ugcMap) => ToPlotInfo(ugcMap, fix: true);

        // fix: false for a row that is not saved as read (a plot buy, extend or forfeit builds the result before its
        // conditional update), so the home expiry fixup does not save anything first.
        private PlotInfo? ToPlotInfo(UgcMap? ugcMap, bool fix) {
            if (ugcMap == null || !game.mapMetadata.TryGetUgc(ugcMap.MapId, out UgcMapMetadata? metadata)) {
                return null;
            }

            if (!metadata.Plots.TryGetValue(ugcMap.Number, out UgcMapGroup? group)) {
                return null;
            }

            if (fix && !ValidateAndFixHomeExpiryTime(ugcMap)) {
                return null;
            }

            return new PlotInfo(group) {
                Id = ugcMap.Id,
                OwnerId = ugcMap.OwnerId,
                MapId = ugcMap.MapId,
                Number = ugcMap.Number,
                Name = ugcMap.Name,
                ApartmentNumber = 0,
                ExpiryTime = ugcMap.ExpiryTime.ToUnixTimeSeconds(),
            };
        }

        private HomeLayout? ToHomeLayout(Model.HomeLayout? model) {
            if (model == null) {
                return null;
            }

            List<PlotCube> cubes = model.Cubes.Select(ToPlotCube)
                .Where(cube => cube != null)
                .ToList()!;

            return new HomeLayout(model.Uid, model.Id, model.Name, model.Area, model.Height, model.Timestamp, cubes) {
                Background = model.Background,
                Lighting = model.Lighting,
                Camera = model.Camera,
            };
        }

        // Converts model to interact cube if possible, otherwise returns null.
        private InteractCube? ToInteractCube(Model.InteractCube? model) {
            if (model == null) {
                return null;
            }

            return game.functionCubeMetadata.TryGet(model.ObjectCode, out FunctionCubeMetadata? metadata) ? model.Convert(metadata, model.NoticeSettings, model.PortalSettings) : null;
        }

        private PlotCube? ToPlotCube(HomeLayoutCube? model) {
            if (model == null) {
                return null;
            }

            if (!game.itemMetadata.TryGet(model.ItemId, out ItemMetadata? itemMetadata)) {
                return null;
            }

            return new PlotCube(itemMetadata, model.Id, model.Template) {
                Position = new Vector3B(model.X, model.Y, model.Z),
                Rotation = model.Rotation,
                Interact = ToInteractCube(model.Interact),
                Type = PlotCube.CubeType.Construction,
            };
        }

        private PlotCube? ToPlotCube(UgcMapCube? model) {
            if (model == null) {
                return null;
            }

            if (!game.itemMetadata.TryGet(model.ItemId, out ItemMetadata? itemMetadata)) {
                return null;
            }

            return new PlotCube(itemMetadata, model.Id, model.Template) {
                Position = new Vector3B(model.X, model.Y, model.Z),
                Rotation = model.Rotation,
                Interact = ToInteractCube(model.Interact),
                Type = PlotCube.CubeType.Construction,
                // A cube placed holding its item's past fixed end date loads with none, so a pickup gives back the
                // expiry a new item is made with (FurnishingManager.KeptExpiry), not an expired item.
                ExpiryTime = Maple2.Model.Game.Item.HoldsPastFixedEnd(model.ExpiryTime, itemMetadata.Life.ExpirationTimestamp,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ? 0 : model.ExpiryTime,
            };
        }

        private bool ValidateAndFixHomeExpiryTime(UgcMap ugcMap) {
            if (!string.IsNullOrEmpty(ugcMap.Name) && ugcMap.MapId is Constant.DefaultHomeMapId && ugcMap.ExpiryTime != Home.HomeExpiryTime) {
                Logger.LogError("Plot {Id} for {OwnerId} is initialized but it's ExpiryTime is not set to Home.HomeExpiryTime. Why?", ugcMap.Id, ugcMap.OwnerId);

                ugcMap.ExpiryTime = Home.HomeExpiryTime;
                Context.UgcMap.Update(ugcMap);
                return Context.TrySaveChanges();
            }
            return true;
        }
    }
}
