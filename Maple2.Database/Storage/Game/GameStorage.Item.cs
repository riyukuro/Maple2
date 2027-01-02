using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using Maple2.Database.Extensions;
using Maple2.Database.Model;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Item = Maple2.Model.Game.Item;
using PetConfig = Maple2.Model.Game.PetConfig;
using UgcItemLook = Maple2.Model.Game.UgcItemLook;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    // The item data an item row of the game DB is loaded with. None when the id has no item data, or when the
    // played client lacks the item (PlayedClientItems.CanCreate): the client crashes on the packet of such an
    // item, so it is left out of the inventory, storage, mail, market and buyback lists the way an item without
    // data is. Its row stays as it is, and the item is back once the data has it again.
    private bool TryGetItemMetadata(int itemId, [NotNullWhen(true)] out ItemMetadata? metadata) {
        return itemMetadata.TryGet(itemId, out metadata) && PlayedClientItems.CanCreate(metadata);
    }

    // The values each item object's row was last stored with by a save of this server (SaveItems), or was loaded with
    // (SeedLoaded) or created with (KeepNew), kept while the object lives: a save finding them unchanged does not write
    // the row. A Clone has none: its first save writes its row. Every other write of an item row (a split's source row, a
    // home's stack join, a doll move, a mail, the black market) forgets what any object holds for that row (ForgetRows),
    // so the next save writes it: each row id has a write stamp (one of RowWrites' slots, set from the rising WriteClock at each
    // write), and kept values count only while it is the one they were kept at.
    // Two objects of one row (a home's cube and its copy) each bump the count with their saves, so neither skips a
    // write after the other's. Two saves of one object that overlap (two threads) keep nothing: Pending is the saves
    // in flight, and a save is skipped only with none; a keep whose count was moved meanwhile drops the values.
    private static readonly ConditionalWeakTable<Item, Stored> StoredRows = new();
    private static readonly long[] RowWrites = new long[1 << 18];
    private static long WriteClock;
    private static (IClrPropertyGetter Getter, ValueConverter? Converter)[]? ItemColumns;
    private static int LastModifiedColumn = -1;
    private static int OwnerColumn = -1;
    private static int AmountColumn = -1;

    private sealed class Stored {
        public object?[]? Values;
        public long Uid;
        public long Stamp;
        public int Pending;
        public long? Owner; // the owner the row had at this object's load or last stored write; null: not known
        public long GoneUid; // the row was gone at a save that went on without it (LeaveOutGoneRows)
    }

    // unchecked: the Debug build checks overflow, and this hash multiply wraps on purpose.
    private static ref long RowWrite(long uid) => ref RowWrites[(int) (unchecked((ulong) uid * 0x9E3779B97F4A7C15UL) >> 46)];

    // Moves row uid's stamp on: a stamp is never set twice to one value, so values kept at an earlier one no longer count.
    // The stamp only rises: a write that took its clock value before another one's stores it only while it is higher
    // (a plain store after a stall would set the slot back to an older value, which a load's clock may have passed).
    private static void BumpRow(long uid) {
        long next = Interlocked.Increment(ref WriteClock);
        ref long slot = ref RowWrite(uid);
        long current = Volatile.Read(ref slot);
        while (current < next) {
            long seen = Interlocked.CompareExchange(ref slot, next, current);
            if (seen == current) {
                return;
            }
            current = seen;
        }
    }

    // The owners whose item rows no other process writes while they are held (count of holds by owner id). A row
    // loaded here is seeded only when its owner is held: the RowWrites stamps are this process's, so a write by
    // another game server after the load would never reach the seed, and every save here would skip the row while
    // the DB keeps the other write (an item lost at the next login, or doubled). A session holds its account and
    // character from its entry when it took the account lock there (the save of the channel it came from holds the
    // lock until it is stored, and that session saves nothing after it); a session without the lock seeds nothing.
    // The ids of owners other than accounts and characters (pets, cubes, mails) are never held: their rows are
    // written by sessions and fields of other servers too (a home's doll, a mail sent). Account, character and item
    // ids are in separate ranges (the auto increment starts of their tables), so no other owner's id equals one held.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> HeldOwners = new();

    // Holds owners until the result is disposed (once).
    public static IDisposable HoldOwners(params long[] owners) {
        foreach (long owner in owners) {
            HeldOwners.AddOrUpdate(owner, 1, (_, count) => count + 1);
        }
        return new OwnersHold(owners);
    }

    private sealed class OwnersHold(long[] owners) : IDisposable {
        private int disposed;

        public void Dispose() {
            if (Interlocked.Exchange(ref disposed, 1) != 0) {
                return;
            }
            foreach (long owner in owners) {
                while (HeldOwners.TryGetValue(owner, out int count)) {
                    if (count <= 1 ? HeldOwners.TryRemove(new KeyValuePair<long, int>(owner, count)) : HeldOwners.TryUpdate(owner, count - 1, count)) {
                        break;
                    }
                }
            }
        }
    }

    // A test's step between a seeding load's query and its seeds (a write of a row the query read).
    internal static Action? AfterSeedingQuery;

    // Forgets what any item object holds for rows uids.
    private static void ForgetRows(IEnumerable<long> uids) {
        foreach (long uid in uids) {
            BumpRow(uid);
        }
    }

    public partial class Request {
        // Runs write, a write of rows uids, forgetting what any item object holds for them before it and again once it
        // is done: outside a transaction when write returns, in one when the transaction ends (a save between the write
        // and its commit may keep the values the commit then overwrites).
        private T WriteForgetting<T>(long[] uids, Func<T> write) {
            ForgetRows(uids);
            if (IsTransaction) {
                AfterEnd(() => ForgetRows(uids), () => ForgetRows(uids));
                return write();
            }
            try {
                return write();
            } finally {
                ForgetRows(uids);
            }
        }
    }

    public partial class Request {
        public Item? CreateItem(long ownerId, Item item) {
            Model.Item model = item;
            model.OwnerId = ownerId;
            model.Id = 0;
            Context.Item.Add(model);

            long clock = Volatile.Read(ref WriteClock);
            return Context.TrySaveChanges() ? KeepNew(clock, model) : null;
        }

        // The item of a row this request has just inserted. The object keeps the row's values as a save had stored them,
        // once the transaction commits: a part dropped off a stack was written by its split and again when it landed,
        // each time with a commit the map waited for, and a picked up item again at the next save of the bag. Nothing is
        // kept when the row was written since clock, the write clock read before the insert, or when a save of the item
        // would not write exactly the row inserted.
        private Item? KeepNew(long clock, Model.Item model) {
            Item? item = ToItem(model);
            if (item == null || SavedRow(item, model) == null) {
                return item;
            }
            var written = new List<Written>();
            if (ToWrite(item, model.OwnerId, written) == null) {
                return item;
            }
            if (written[0].Stamp > clock) {
                DropStoredRows(written);
            } else {
                KeepStoredRows(written);
            }
            return item;
        }

        // The split-off part becomes a new row. The source row's lowered amount is written in the same
        // save, or after a crash before the next character save the database holds both the whole stack
        // and the split-off part. The caller lowers the in-memory amount after this returns.
        // The context does not track queries by default, so the source row is loaded tracked; an untracked
        // row's new amount would not be part of the save.
        public Item? SplitItem(long ownerId, Item item, int amount) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            // A source row that is gone gives no piece: writing one anyway made an item from nothing.
            Model.Item? source = Context.Item.Find(item.Uid);
            if (source == null) {
                return null;
            }
            source.Amount = item.Amount - amount;

            Model.Item model = item;
            model.Amount = amount;
            model.OwnerId = ownerId;
            model.Slot = -1;
            model.Group = ItemGroup.Default;
            model.Id = 0;
            Context.Item.Add(model);

            long clock = 0;
            return WriteForgetting([item.Uid], () => {
                clock = Volatile.Read(ref WriteClock);
                return Context.TrySaveChanges();
            }) ? KeepNew(clock, model) : null;
        }

        public List<Item>? CreateItems(long ownerId, params Item[] items) {
            var models = new Model.Item[items.Length];
            for (int i = 0; i < items.Length; i++) {
                models[i] = items[i];
                models[i].OwnerId = ownerId;
                models[i].Id = 0;
                Context.Item.Add(models[i]);
            }

            long clock = Volatile.Read(ref WriteClock);
            if (!Context.TrySaveChanges()) {
                return null;
            }

            return models.Select(model => KeepNew(clock, model)).Where(item => item != null).ToList()!;
        }

        public Item? GetItem(long itemUid) {
            Seeding seeding = StartSeeding(tracking: true); // Find gives a tracked row as it is tracked
            Model.Item? model = Context.Item.Find(itemUid);
            AfterSeedingQuery?.Invoke();
            Item? item = ToItem(model);
            if (item != null) {
                SeedLoaded(seeding, item, model!);
                MarkPetBags([item]);
            }
            return item;
        }

        public UgcItemLook? GetTemplate(long itemUid) {
            ItemSubType? model = Context.Item.Select(item => new {
                item.Id,
                item.SubType,
            }).FirstOrDefault(result => result.Id == itemUid)?.SubType;
            if (model is not ItemUgc ugcModel) {
                return null;
            }

            return ugcModel.Template;
        }

        public IDictionary<ItemGroup, List<Item>> GetItemGroups(long ownerId, params ItemGroup[] groups) {
            return LoadItems(Context.Item.Where(item => item.OwnerId == ownerId && groups.Contains(item.Group)))
                .GroupBy(item => item.Group)
                .ToDictionary(group => group.Key, group => group.ToList());
        }

        public IDictionary<ItemGroup, List<Item>> GetItemGroupsNoTracking(long ownerId, params ItemGroup[] groups) {
            return LoadItems(Context.Item.Where(item => item.OwnerId == ownerId && groups.Contains(item.Group)).AsNoTracking(), noTracking: true)
                .GroupBy(item => item.Group)
                .ToDictionary(group => group.Key, group => group.ToList());
        }

        public Dictionary<InventoryType, List<Item>> GetInventory(long characterId) {
            return LoadItems(Context.Item.Where(item => item.OwnerId == characterId && item.Group == ItemGroup.Default))
                .GroupBy(item => item.Inventory)
                .ToDictionary(group => group.Key, group => group.ToList());
        }

        public (long Mesos, short Expand) GetStorageInfo(long accountId) {
            ItemStorage? info = Context.ItemStorage.Find(accountId);
            if (info == null) {
                return (0, 0);
            }

            return (info.Meso, info.Expand);
        }

        public PetConfig GetPetConfig(long itemUid) {
            return Context.PetConfig.Find(itemUid) ?? new PetConfig();
        }

        public List<Item> GetStorage(long accountId) {
            return LoadItems(Context.Item.Where(item => item.OwnerId == accountId && item.Group == ItemGroup.Default));
        }

        // Whether a bag row of the item id lies in the account's storage (owner = the account, when withStorage) or in
        // the bag of a pet whose row the character or the account owns (a pet's bag is keyed by the pet's uid). The
        // character's own bag and worn rows are not read: the session's memory holds those.
        public bool StoredOrInPetBag(int itemId, long characterId, long accountId, bool withStorage) {
            IQueryable<long> pets = Context.Item
                .Where(pet => (pet.OwnerId == characterId || pet.OwnerId == accountId) && pet.Group == ItemGroup.Default)
                .Select(pet => pet.Id);
            return Context.Item.Any(row => row.ItemId == itemId && row.Group == ItemGroup.Default
                && ((withStorage && row.OwnerId == accountId) || pets.Contains(row.OwnerId)));
        }

        // The ones of ownerIds that own a bag row (a pet's bag is keyed by the pet's uid, PetManager).
        public HashSet<long> OwnersWithItems(ICollection<long> ownerIds) {
            if (ownerIds.Count == 0) {
                return [];
            }
            return Context.Item.Where(item => ownerIds.Contains(item.OwnerId) && item.Group == ItemGroup.Default)
                .Select(item => item.OwnerId).Distinct().ToHashSet();
        }

        public List<Item> GetSavedHairs(long characterId) {
            return LoadItems(Context.Item.Where(item => item.OwnerId == characterId && item.Group == ItemGroup.SavedHair));
        }

        // A mail's items. Mannequin items are keyed by cube uid, which another table's id (a mail's) can equal.
        public List<Item> GetAllItems(long ownerId) {
            return LoadItems(Context.Item.Where(item => item.OwnerId == ownerId && item.Group != ItemGroup.FittingDoll));
        }

        // The items of the rows query loads (rows without item data left out), each seeded with the values its row
        // was loaded with (SeedLoaded). All rows are read before any is seeded: a load that fails seeds nothing.
        private List<Item> LoadItems(IQueryable<Model.Item> query, bool noTracking = false) {
            Seeding seeding = StartSeeding(!noTracking && Context.ChangeTracker.QueryTrackingBehavior == QueryTrackingBehavior.TrackAll);
            List<Model.Item> models = query.ToList();
            AfterSeedingQuery?.Invoke();
            var items = new List<Item>(models.Count);
            foreach (Model.Item model in models) {
                Item? item = ToItem(model);
                if (item != null) {
                    SeedLoaded(seeding, item, model);
                    items.Add(item);
                }
            }
            MarkPetBags(items);
            return items;
        }

        // ItemPet.HasItems is not a column: it says whether the pet's bag (rows owned by the pet's uid, PetManager)
        // holds items, so it is read from the bag rows wherever a pet item is loaded (inventory, account storage,
        // a mail's items). Destroy, dismantle, sell, evolve and fusion refuse such a pet; the flag goes with the
        // item object (Item.Clone) through a trade, and PetManager writes it when the pet is put away.
        private void MarkPetBags(List<Item> items) {
            List<Item> pets = items.Where(item => item.Pet != null).ToList();
            HashSet<long> withItems = OwnersWithItems(pets.Select(item => item.Uid).ToList());
            foreach (Item pet in pets) {
                pet.Pet!.HasItems = withItems.Contains(pet.Uid);
            }
        }

        // A load's start: the write clock read before its query, and which rows it gives may not be the DB's. In a
        // transaction any may be its own uncommitted writes; a tracking query gives a row this request tracks already
        // as it was loaded or changed then, not as the DB holds it now.
        private sealed record Seeding(long Clock, bool Fresh, HashSet<long>? Tracked);

        private Seeding StartSeeding(bool tracking) {
            long clock = Volatile.Read(ref WriteClock);
            if (Context.Database.CurrentTransaction != null) {
                return new Seeding(clock, false, null);
            }
            return new Seeding(clock, true, tracking ? TrackedItems().Keys.ToHashSet() : null);
        }

        // Keeps for a loaded item the values its row was loaded with, as a save had stored them: its first save
        // writes the row only when it changed since. Only when the row was not written since the load's query began
        // (its stamp is not past the clock read before it; a write after that moves the stamp past it, so values kept
        // at the stamp read here no longer count either), and only when a save of the item as loaded would write
        // exactly the row loaded: an item the conversion changed (RepairEnchant) is written. LastModified is left out:
        // every write sets it to the minimum time, and a row a save skips keeps its own. The times compare to the
        // second: the item holds whole seconds (CreationTime, ExpiryTime), the row the fraction the DB gave it at its
        // insert, which a write would cut off; it loads as the same second either way.
        private static bool SameStored(object? saved, object? loaded) {
            if (saved is DateTime savedTime && loaded is DateTime loadedTime) {
                return savedTime.Ticks / TimeSpan.TicksPerSecond == loadedTime.Ticks / TimeSpan.TicksPerSecond;
            }
            return Equals(saved, loaded);
        }

        // The values a save of item writes to its row model; null when they are not the ones the row has.
        private object?[]? SavedRow(Item item, Model.Item model) {
            object?[] stored = RowValues(model);
            Model.Item saved = item;
            saved.OwnerId = model.OwnerId;
            object?[] row = RowValues(saved);
            for (int i = 0; i < row.Length; i++) {
                if (i != LastModifiedColumn && !SameStored(row[i], stored[i])) {
                    return null;
                }
            }
            return row;
        }

        private void SeedLoaded(Seeding seeding, Item item, Model.Item model) {
            if (!seeding.Fresh || seeding.Tracked?.Contains(model.Id) == true) {
                return;
            }
            StoredRows.GetValue(item, _ => new Stored()).Owner = model.OwnerId;
            if (!HeldOwners.ContainsKey(model.OwnerId)) {
                return;
            }
            long stamp = Volatile.Read(ref RowWrite(model.Id));
            if (stamp > seeding.Clock) {
                return;
            }
            if (SavedRow(item, model) is not { } row) {
                return;
            }
            Stored stored = StoredRows.GetValue(item, _ => new Stored());
            lock (stored) {
                if (stored.Pending == 0 && stored.Values == null) {
                    (stored.Values, stored.Uid, stored.Stamp) = (row, model.Id, stamp);
                }
            }
        }

        public bool SaveItems(long ownerId, params Item[] items) => SaveItems(ownerId, items, []);

        // An item row that is gone (0 rows updated) fails a save, and with it everything in the same transaction. Two
        // ways out, in every SaveItems:
        // - The row is written again when nobody else can have had it: the last write of it was this item object's, to
        //   owner 0 with an amount (a drop, a sold item), and this process has not written the row since. Rows of
        //   owner 0 are loaded by nobody, so no other server can have taken it. A row whose last known owner was a
        //   character, a mail or anything else is never written again: that owner may have given the item away or
        //   used it up, and a second one would be made.
        // - Otherwise the save fails, except on a request with LeaveOutGoneRows (a session's save): the row is left
        //   out, logged once, and the rest is stored. The item stays in the session's memory until it ends, no trade,
        //   mail or sale stores it (they fail), and the next login does not have it.
        public bool LeaveOutGoneRows { get; set; }

        // The item rows this request found gone, or with another owner (TakenRows), and did not write.
        public HashSet<long> GoneItems { get; } = [];

        // The ones of them this request's saves left out while the item was somebody's (not on its way to owner 0): the
        // session takes the items out of its memory once the save is stored (GameSession.TakeLeftOut).
        public HashSet<long> LeftOutItems { get; } = [];

        // The rows of written that have an owner now which they cannot have by what this server knows: neither the one of
        // the item object's load or last stored write, nor the one written. Another Game server (or another object of the
        // row) moved the item, so this object is an old copy: written by row id alone, it took the item from its new owner,
        // who went on with their copy, and one item was two until their logout. An object whose row's owner is not known (just
        // made, or its last write failed or was of unknown outcome) is written as before. One read by primary key; the rows
        // stay locked until the transaction ends.
        private HashSet<long> TakenRows(List<Written> written) {
            var groups = written.Where(write => write.Owner != null)
                .GroupBy(write => (Known: write.Owner!.Value, Target: (long) write.Row[OwnerColumn]!), write => write.Uid)
                .ToList();
            if (groups.Count == 0) {
                return [];
            }
            if (!Context.Database.IsRelational()) {
                return groups.SelectMany(group => {
                    long[] uids = group.ToArray();
                    return Context.Item.AsNoTracking()
                        .Where(row => uids.Contains(row.Id) && row.OwnerId != group.Key.Known && row.OwnerId != group.Key.Target)
                        .Select(row => row.Id).ToList();
                }).ToHashSet();
            }
            string where = string.Join(" OR ", groups.Select(group =>
                $"(`Id` IN ({string.Join(",", group)}) AND `OwnerId` NOT IN ({group.Key.Known},{group.Key.Target}))"));
            return Context.Database.SqlQueryRaw<long>($"SELECT `Id` AS `Value` FROM `item` WHERE {where} FOR UPDATE").ToHashSet();
        }

        // Takes the rows writes off the save: true when it goes on without them, false when it is refused.
        private bool LeaveOut(List<Written> written, IEnumerable<Written> writes, EntityEntry<Model.Item> entry, string why) {
            Model.Item row = entry.Entity;
            GoneItems.Add(row.Id);
            if (!LeaveOutGoneRows) {
                Logger.LogError("Item {Uid} ({ItemId} x{Amount}) not saved for owner {OwnerId}: {Why}", row.Id, row.ItemId, row.Amount, row.OwnerId, why);
                return false;
            }
            entry.State = EntityState.Detached;
            Written[] left = writes.ToArray();
            foreach (Written write in left) {
                written.Remove(write);
                lock (write.Stored) {
                    write.Stored.GoneUid = row.Id;
                }
            }
            DropStoredRows(left, refused: true);
            // A write to owner 0 has nothing left to do.
            if (row.OwnerId != 0) {
                LeftOutItems.Add(row.Id);
                Logger.LogError("Item {Uid} ({ItemId} x{Amount}) of owner {OwnerId}: {Why}; left out, the rest is saved",
                    row.Id, row.ItemId, row.Amount, row.OwnerId, why);
            }
            return true;
        }

        // The save in progress wrote nothing (Refuse).
        private bool rowsRefused;

        // A refused save writes nothing: its rows are not left for a later save of this request.
        private bool Refuse(Dictionary<long, EntityEntry<Model.Item>> tracked, List<Written> written) {
            rowsRefused = true;
            foreach (Written write in written) {
                tracked[write.Uid].State = EntityState.Detached;
            }
            return false;
        }

        // Saves the tracked rows of written (see LeaveOutGoneRows). A row left out is taken off written.
        private bool SaveWritten(List<Written> written, Dictionary<long, EntityEntry<Model.Item>> tracked) {
            int failed = FailedSaves;
            DbUpdateConcurrencyException? conflict = null;
            try {
                HashSet<long> taken = TakenRows(written);
                bool refused = false;
                foreach (IGrouping<long, Written> writes in written.Where(write => taken.Contains(write.Uid)).ToLookup(write => write.Uid)) {
                    refused |= !LeaveOut(written, writes, tracked[writes.Key], "its row has another owner");
                }
                if (refused) {
                    CountFailedSave();
                    return Refuse(tracked, written);
                }
                if (taken.Count > 0 && !Context.ChangeTracker.HasChanges() || Context.TrySaveChanges(out conflict)) {
                    return true;
                }
                if (conflict == null) {
                    return false;
                }
                HashSet<long> stored = StoredUids(written.Select(write => write.Uid).Distinct().ToArray());
                ILookup<long, Written> gone = written.Where(write => !stored.Contains(write.Uid)).ToLookup(write => write.Uid);
                refused = gone.Count == 0;
                foreach (IGrouping<long, Written> writes in gone) {
                    EntityEntry<Model.Item> entry = tracked[writes.Key];
                    Model.Item row = entry.Entity;
                    if (writes.Any(write => write.Unowned)) {
                        entry.State = EntityState.Added;
                        Logger.LogWarning("Item {Uid} ({ItemId} x{Amount}): its row was gone and nobody else had it, written again for owner {OwnerId}",
                            row.Id, row.ItemId, row.Amount, row.OwnerId);
                        continue;
                    }
                    refused |= !LeaveOut(written, writes, entry, "its row is gone and may have had another owner since");
                }
                if (refused) {
                    Logger.LogError(conflict, "Item rows not saved");
                    return Refuse(tracked, written);
                }
                if (Context.ChangeTracker.HasChanges() && !Context.TrySaveChanges()) {
                    return false;
                }
                SaveMadeGood(failed);
                return true;
            } catch (Exception ex) {
                CountFailedSave();
                Logger.LogError(ex, "Item rows not saved: their stored owners could not be read");
                return Refuse(tracked, written);
            }
        }

        // The ones of uids that have a row now. A transaction's plain read may still show a row deleted since the
        // transaction began, so the rows are read for update.
        private HashSet<long> StoredUids(long[] uids) {
            if (!Context.Database.IsRelational()) {
                return Context.Item.AsNoTracking().Where(row => uids.Contains(row.Id)).Select(row => row.Id).ToHashSet();
            }
            return Context.Database.SqlQueryRaw<long>($"SELECT `Id` AS `Value` FROM `item` WHERE `Id` IN ({string.Join(",", uids)}) FOR UPDATE").ToHashSet();
        }

        // The item rows this request's saves (SaveItems) have written, for the session's save log.
        public int ItemRowsWritten { get; private set; }

        // Saves |items| to ownerId and |discard| to owner 0 in one save: both are written or neither. An item whose row
        // would be written with the values it was last stored with (by this item object, see StoredRows) is not
        // written again: a session save wrote every row of the bag, storage and equips each time.
        public bool SaveItems(long ownerId, Item[] items, Item[] discard) {
            if (Copying) {
                return CopyItems(ownerId, items, discard);
            }
            Dictionary<long, EntityEntry<Model.Item>>? tracked = null;
            var written = new List<Written>();
            bool saved = false;
            rowsRefused = false;
            try {
                foreach ((Item item, long owner) in items.Select(item => (item, ownerId)).Concat(discard.Select(item => (item, 0L)))) {
                    if (ToWrite(item, owner, written) is not { } model) {
                        continue;
                    }
                    // A row this request created (CreateItem) is still tracked; updating a second instance of it threw,
                    // so a new item that merged in part into a stack was not saved and the add stopped half way. The
                    // tracked rows are listed once: each lookup ran DetectChanges over every tracked row.
                    tracked ??= TrackedItems();
                    if (tracked.Remove(model.Id, out EntityEntry<Model.Item>? entry)) {
                        entry.State = EntityState.Detached;
                    }
                    tracked[model.Id] = Context.Item.Update(model);
                }
                // Another write pending on this request is saved here as before.
                if (written.Count == 0 && !Context.ChangeTracker.HasChanges()) {
                    return true;
                }

                saved = tracked == null ? Context.TrySaveChanges() : SaveChecked(written, tracked);
                ItemRowsWritten += written.Count;
                return saved;
            } finally {
                if (saved) {
                    KeepStoredRows(written);
                } else {
                    DropStoredRows(written, rowsRefused);
                }
            }
        }

        // SaveWritten; outside a transaction in one of its own, so that the owners it read still hold at the write.
        private bool SaveChecked(List<Written> written, Dictionary<long, EntityEntry<Model.Item>> tracked) {
            if (Context.Database.CurrentTransaction != null || !Context.Database.IsRelational() || written.All(write => write.Owner == null)) {
                return SaveWritten(written, tracked);
            }
            try {
                using IDbContextTransaction own = Context.Database.BeginTransaction();
                if (!SaveWritten(written, tracked)) {
                    return false; // rolled back when it is disposed
                }
                own.Commit();
                return true;
            } catch (Exception ex) {
                CountFailedSave();
                Logger.LogError(ex, "Item rows not saved");
                return false;
            }
        }

        // The row of item to write for owner, added to written; null when it has none or is stored with these values.
        private Model.Item? ToWrite(Item item, long owner, List<Written> written) {
            if (item.Uid == 0) {
                return null;
            }

            Model.Item model = item;
            model.OwnerId = owner;
            object?[] row = RowValues(model);
            Stored stored = StoredRows.GetValue(item, _ => new Stored());
            long stamp;
            bool unowned;
            long? storedOwner;
            lock (stored) {
                if (LeaveOutGoneRows && stored.GoneUid == model.Id) {
                    if (owner != 0) {
                        LeftOutItems.Add(model.Id); // still held: it could not be taken out yet
                    }
                    return null;
                }
                stamp = Volatile.Read(ref RowWrite(model.Id));
                bool known = stored.Pending == 0 && stored.Values != null && stored.Uid == model.Id && stored.Stamp == stamp;
                if (known && stored.Values!.SequenceEqual(row)) {
                    return null;
                }
                storedOwner = stored.Owner;
                unowned = known && stored.Values![OwnerColumn] is 0L && stored.Values[AmountColumn] is > 0;
                stored.Pending++;
            }
            written.Add(new Written(stored, model.Id, row, stamp, unowned, storedOwner));
            return model;
        }

        // Whether item's row is known to be stored for ownerId as the item is now: a save of it would write nothing.
        public bool IsStored(long ownerId, Item item) {
            Model.Item model = item;
            model.OwnerId = ownerId;
            object?[] row = RowValues(model);
            if (!StoredRows.TryGetValue(item, out Stored? stored)) {
                return false;
            }
            lock (stored) {
                return stored.Pending == 0 && stored.Values != null && stored.Uid == model.Id
                    && stored.Stamp == Volatile.Read(ref RowWrite(model.Id)) && stored.Values.SequenceEqual(row);
            }
        }

        // SaveItems of a copy: the rows are taken now and written later (WriteCopy). A row anything else has written
        // meanwhile (its stamp moved) makes the whole copy outdated: the item may be another owner's by then.
        private bool CopyItems(long ownerId, Item[] items, Item[] discard) {
            var written = new List<Written>();
            var models = new List<Model.Item>();
            // Before the rows: a conversion that throws drops those taken so far with the copy.
            AfterEnd(() => MarkStored(written), () => DropStoredRows(written), anyThread: true);
            foreach ((Item item, long owner) in items.Select(item => (item, ownerId)).Concat(discard.Select(item => (item, 0L)))) {
                if (ToWrite(item, owner, written) is not { } model) {
                    continue;
                }
                model.Detach();
                models.Add(model);
            }
            if (models.Count == 0) {
                return true;
            }
            return Step(() => {
                if (written.Any(write => Volatile.Read(ref RowWrite(write.Uid)) != write.Stamp)) {
                    Outdated = true;
                    return false;
                }
                Dictionary<long, EntityEntry<Model.Item>> tracked = TrackedItems();
                foreach (Model.Item model in models) {
                    if (tracked.Remove(model.Id, out EntityEntry<Model.Item>? entry)) {
                        entry.State = EntityState.Detached;
                    }
                    tracked[model.Id] = Context.Item.Update(model);
                }
                bool saved = SaveWritten(written, tracked);
                ItemRowsWritten += written.Count;
                return saved;
            });
        }

        // Unowned: the row was last written by this item object, to owner 0 with an amount, and not since.
        // Owner: the owner the row had when this item object was loaded or last stored, null when not known.
        private readonly record struct Written(Stored Stored, long Uid, object?[] Row, long Stamp, bool Unowned, long? Owner);

        private Dictionary<long, EntityEntry<Model.Item>> TrackedItems() {
            bool detect = Context.ChangeTracker.AutoDetectChangesEnabled;
            Context.ChangeTracker.AutoDetectChangesEnabled = false;
            try {
                return Context.ChangeTracker.Entries<Model.Item>().ToDictionary(entry => entry.Entity.Id);
            } finally {
                Context.ChangeTracker.AutoDetectChangesEnabled = detect;
            }
        }

        // The rows written are known stored once the request's transaction commits; on a rollback (or a commit whose
        // answer was lost) they are not. In a transaction this request does not hold (MoveItem's) they are not known
        // either, so the next save writes them. A row is kept only when its write count is still the one read before
        // the write (no other write of it since, this object's or another's), and it moves on.
        private void KeepStoredRows(List<Written> written) {
            if (!IsTransaction && Context.Database.CurrentTransaction != null) {
                DropStoredRows(written);
                return;
            }
            AfterEnd(() => MarkStored(written), () => DropStoredRows(written), anyThread: true);
        }

        private static void MarkStored(List<Written> written) {
            foreach (Written write in written) {
                lock (write.Stored) {
                    write.Stored.Pending--;
                    long next = Interlocked.Increment(ref WriteClock);
                    if (Interlocked.CompareExchange(ref RowWrite(write.Uid), next, write.Stamp) == write.Stamp) {
                        (write.Stored.Values, write.Stored.Uid, write.Stored.Stamp) = (write.Row, write.Uid, next);
                        write.Stored.Owner = (long) write.Row[OwnerColumn]!;
                    } else {
                        write.Stored.Values = null;
                        write.Stored.Owner = null;
                        BumpRow(write.Uid);
                    }
                }
            }
        }

        // A write that may or may not be stored: nothing is kept for it, and what other objects keep for its row is
        // forgotten (the row may hold this write's values).
        // refused: nothing was written, so the owner the row was known to have still holds (forgotten, the next try of an
        // old copy would go through unchecked).
        private static void DropStoredRows(IEnumerable<Written> written, bool refused = false) {
            foreach (Written write in written) {
                lock (write.Stored) {
                    write.Stored.Pending--;
                    write.Stored.Values = null;
                    if (!refused) {
                        write.Stored.Owner = null;
                    }
                }
                BumpRow(write.Uid);
            }
        }

        // The values item's row is written with: each column's value, the JSON columns as the text written.
        private object?[] RowValues(Model.Item model) {
            if (ItemColumns == null) {
                IProperty[] properties = Context.Model.FindEntityType(typeof(Model.Item))!.GetProperties().ToArray();
                LastModifiedColumn = Array.FindIndex(properties, property => property.Name == nameof(Model.Item.LastModified));
                OwnerColumn = Array.FindIndex(properties, property => property.Name == nameof(Model.Item.OwnerId));
                AmountColumn = Array.FindIndex(properties, property => property.Name == nameof(Model.Item.Amount));
                ItemColumns = properties.Select(property => (property.GetGetter(), property.GetValueConverter())).ToArray();
            }
            var row = new object?[ItemColumns.Length];
            for (int i = 0; i < row.Length; i++) {
                (IClrPropertyGetter getter, ValueConverter? converter) = ItemColumns[i];
                object? value = getter.GetClrValue(model);
                row[i] = converter == null || value == null ? value : converter.ConvertToProvider(value);
            }
            return row;
        }

        // Saves item to toOwnerId only while its row is still owned by fromOwnerId in fromGroup, so a copy of the item
        // kept in memory by another server (a fitting doll loaded in two field instances) cannot move the row twice.
        // On a relational DB the test is one conditional update in the same transaction as the save; false when the
        // row has moved, or the save failed (nothing is changed then).
        public bool MoveItem(Item item, long fromOwnerId, ItemGroup fromGroup, long toOwnerId) {
            long uid = item.Uid;
            try {
                using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                IQueryable<Model.Item> held = Context.Item.Where(row => row.Id == uid && row.OwnerId == fromOwnerId && row.Group == fromGroup);
                int rows = Context.Database.IsRelational()
                    ? held.ExecuteUpdate(update => update.SetProperty(row => row.OwnerId, toOwnerId))
                    : held.AsNoTracking().Count();
                if (rows != 1 || !SaveItems(toOwnerId, item)) {
                    return false; // the transaction is rolled back when it is disposed
                }

                transaction.Commit();
                return true;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to move item {ItemUid} from {FromOwnerId} to {ToOwnerId}", uid, fromOwnerId, toOwnerId);
                return false;
            } finally {
                ForgetRows([uid]); // its own transaction has ended (see ForgetRows)
            }
        }

        // The items on the fitting doll of cube cubeUid leave it for their owners (ownerOf), written in the caller's
        // transaction, which is the one the cube's row goes in: the items leave the doll when that is committed, or
        // stay on it. An item another instance of the home took off meanwhile is left out. Null when the database did
        // not take it; the caller's transaction must not be committed then. The cube's row is locked first, so no item
        // is put on after the read; the transaction must be read committed to see one put on just before.
        public IReadOnlyList<Item>? TakeFittingDollItems(long cubeUid, long plotId, Func<Item, long> ownerOf) {
            try {
                LockDollCube(cubeUid, plotId);
                List<Item> items = GetItemGroups(cubeUid, ItemGroup.FittingDoll).TryGetValue(ItemGroup.FittingDoll, out List<Item>? worn) ? worn : [];
                if (items.Count == 0) {
                    return [];
                }
                return WriteForgetting<IReadOnlyList<Item>?>(items.Select(item => item.Uid).ToArray(), () => {
                    var taken = new List<Item>();
                    foreach (Item item in items) {
                        long uid = item.Uid;
                        long ownerId = ownerOf(item);
                        IQueryable<Model.Item> held = Context.Item.Where(row => row.Id == uid && row.OwnerId == cubeUid && row.Group == ItemGroup.FittingDoll);
                        int rows = Context.Database.IsRelational()
                            ? held.ExecuteUpdate(update => update.SetProperty(row => row.OwnerId, ownerId))
                            : held.AsNoTracking().Count();
                        if (rows != 1) {
                            continue;
                        }
                        item.Group = ItemGroup.Default;
                        item.Slot = -1;
                        if (!SaveItems(ownerId, item)) {
                            return null;
                        }
                        taken.Add(item);
                    }
                    return taken;
                });
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to take the items off fitting doll {CubeUid}", cubeUid);
                return null;
            }
        }

        // Whether the mannequin's cube still has its row on the plot, which is locked until the end of the transaction:
        // the cube's return or a plot save that deletes the row waits for a put on, or the put on for it, and the later
        // one sees what the earlier one stored.
        private bool LockDollCube(long cubeUid, long plotId) {
            if (!Context.Database.IsRelational()) {
                return Context.UgcMapCube.Any(cube => cube.Id == cubeUid && cube.UgcMapId == plotId);
            }
            return Context.Database
                .SqlQueryRaw<long>("SELECT `Id` AS `Value` FROM `ugcmap-cube` WHERE `Id` = {0} AND `UgcMapId` = {1} FOR UPDATE", cubeUid, plotId)
                .ToList().Count > 0;
        }

        // Puts a character's inventory item on the fitting doll of cube cubeUid, in the same transaction checking that the
        // cube is still placed on plot plotId. The row is not tested: the inventory is saved lazily, so the row of an
        // item just unequipped or taken from mail may not be the character's yet; the session's inventory holds it.
        public ItemMove PutOnFittingDoll(Item item, long cubeUid, long plotId) {
            try {
                using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                if (!LockDollCube(cubeUid, plotId)) {
                    return ItemMove.TargetGone;
                }
                if (!SaveItems(cubeUid, item)) {
                    return ItemMove.Failed; // the transaction is rolled back when it is disposed
                }

                transaction.Commit();
                return ItemMove.Moved;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to put item {ItemUid} on fitting doll {CubeUid}", item.Uid, cubeUid);
                return ItemMove.Failed;
            } finally {
                ForgetRows([item.Uid]);
            }
        }

        // Swaps items between the fitting doll of cube cubeUid and character characterId in one transaction and one
        // save: toDoll become the cube's, toCharacter the character's. The cube must still be placed on plot plotId
        // (TargetGone), and each of toCharacter must still be on the doll (SourceGone: the same home open on another
        // channel took it); then nothing is written. The rows of toDoll are not tested, as in PutOnFittingDoll.
        public ItemMove SwapFittingDoll(long cubeUid, long plotId, long characterId, IReadOnlyCollection<Item> toDoll,
                                        IReadOnlyCollection<Item> toCharacter) {
            try {
                using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                if (!LockDollCube(cubeUid, plotId)) {
                    return ItemMove.TargetGone;
                }
                foreach (Item item in toCharacter) {
                    long uid = item.Uid;
                    IQueryable<Model.Item> held = Context.Item.Where(row => row.Id == uid && row.OwnerId == cubeUid && row.Group == ItemGroup.FittingDoll);
                    int rows = Context.Database.IsRelational()
                        ? held.ExecuteUpdate(update => update.SetProperty(row => row.OwnerId, characterId))
                        : held.AsNoTracking().Count();
                    if (rows != 1) {
                        return ItemMove.SourceGone; // the transaction is rolled back when it is disposed
                    }
                }
                ForgetRows(toDoll.Concat(toCharacter).Select(item => item.Uid));
                foreach ((Item item, long ownerId) in toDoll.Select(item => (item, cubeUid)).Concat(toCharacter.Select(item => (item, characterId)))) {
                    Model.Item model = item;
                    model.OwnerId = ownerId;
                    Context.Item.Update(model);
                }
                if (!Context.TrySaveChanges()) {
                    return ItemMove.Failed;
                }

                transaction.Commit();
                return ItemMove.Moved;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to swap items with fitting doll {CubeUid}", cubeUid);
                return ItemMove.Failed;
            } finally {
                // Written past SaveItems: what the objects know of their rows, the owner too, is no longer so.
                foreach (Item item in toDoll.Concat(toCharacter)) {
                    if (StoredRows.TryGetValue(item, out Stored? stored)) {
                        lock (stored) {
                            stored.Values = null;
                            stored.Owner = null;
                        }
                    }
                }
                ForgetRows(toDoll.Concat(toCharacter).Select(item => item.Uid));
            }
        }

        // Deletes item uid from the fitting doll of cube cubeUid, only while its row is still on that cube (the same
        // home open on another channel may have taken it off): one conditional delete. False when the row has left the
        // cube or the delete failed (nothing is deleted then).
        public bool DeleteFittingDollItem(long uid, long cubeUid) {
            return WriteForgetting([uid], () => DeleteDollRow(uid, cubeUid));
        }

        private bool DeleteDollRow(long uid, long cubeUid) {
            try {
                IQueryable<Model.Item> held = Context.Item.Where(row => row.Id == uid && row.OwnerId == cubeUid && row.Group == ItemGroup.FittingDoll);
                if (Context.Database.IsRelational()) {
                    return held.ExecuteDelete() == 1;
                }
                Model.Item? row = held.FirstOrDefault();
                if (row == null) {
                    return false;
                }
                Context.Item.Remove(row);
                return Context.TrySaveChanges();
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to delete item {ItemUid} from fitting doll {CubeUid}", uid, cubeUid);
                return false;
            }
        }

        // Deletes the rows of uids that are emptied stacks (owner 0, amount 0: a stack merged into another, or an add
        // merged whole into a stack). Such a row cannot come back to an owner, so it is not left to the delete of
        // unowned rows (SweepUnownedItems). A row that has an owner or an amount
        // again is kept. The number of rows deleted, -1 when the delete failed (nothing is deleted then).
        public int DeleteEmptiedItems(long[] uids) {
            if (uids.Length == 0) {
                return 0;
            }
            return WriteForgetting(uids, () => {
                try {
                    IQueryable<Model.Item> emptied = Context.Item.Where(row => uids.Contains(row.Id) && row.OwnerId == 0 && row.Amount == 0);
                    if (Context.Database.IsRelational()) {
                        return emptied.ExecuteDelete();
                    }
                    // The in-memory store: a row this request wrote is still tracked; it is detached before the row read
                    // untracked is removed (two tracked instances of one id break the next save).
                    List<Model.Item> rows = emptied.AsNoTracking().ToList();
                    Dictionary<long, EntityEntry<Model.Item>> tracked = TrackedItems();
                    foreach (Model.Item row in rows) {
                        if (tracked.TryGetValue(row.Id, out EntityEntry<Model.Item>? entry)) {
                            entry.State = EntityState.Detached;
                        }
                        Context.Item.Remove(row);
                    }
                    return Context.TrySaveChanges() ? rows.Count : -1;
                } catch (Exception ex) {
                    Logger.LogError(ex, "Failed to delete emptied item rows {Uids}: left at owner 0 for the sweep of unowned rows", string.Join(",", uids));
                    return -1;
                }
            });
        }

        // The item object has no owner: the row keeps the one it has (written as 0 it was an unowned row, deleted by
        // the sweep of those, until a save of its owner wrote it back).
        public bool UpdateItem(Item item) {
            long? ownerId = Context.Item.Where(row => row.Id == item.Uid).Select(row => (long?) row.OwnerId).FirstOrDefault();
            if (ownerId is null) {
                return false;
            }
            Model.Item model = item;
            model.OwnerId = ownerId.Value;
            Context.Item.Update(model);

            return WriteForgetting([item.Uid], () => Context.TrySaveChanges());
        }

        // How long an item row stays at owner 0 before it is deleted. Chosen here: a week. A Game server holds such rows
        // for a drop (a minute), a captured pet on the ground (90 s) and a sold item in the buy-back list (as long as
        // the session lives).
        public static readonly TimeSpan UnownedItemLife = TimeSpan.FromDays(7);

        // LastModified before this: the row was written since the last sweep. A save of an item writes the column as the
        // minimum time, whatever owner the row gets.
        private static readonly DateTime SweepMark = new(2000, 1, 1);
        private const int SweepRows = 1000;

        // A time further ahead than this was set by a clock that was wrong: the row gets a new one.
        private static readonly TimeSpan ClockSlack = TimeSpan.FromDays(1);

        // The rows without an owner (used up, thrown away, dropped and not picked up), at the World's start and once a day.
        // Owner 0 is also where a Game server keeps items somebody can still get, and one may be running that this World
        // does not know (yet), so a row goes by its own age only: a sweep sets the time (LastModified) on the rows that
        // have none, and deletes those whose time is older than UnownedItemLife. A row written meanwhile has none again.
        // Read without locks, then written by id in parts: the column has no index, and a statement over the whole table
        // would hold up every item save.
        public (int Marked, int Deleted) SweepUnownedItems(DateTime now) {
            DateTime old = now - UnownedItemLife;
            DateTime ahead = now + ClockSlack;
            var rows = Context.Item.AsNoTracking().Where(row => row.OwnerId == 0).Select(row => new { row.Id, row.LastModified }).ToList();
            int marked = 0;
            foreach (long[] uids in rows.Where(row => row.LastModified < SweepMark || row.LastModified > ahead).Select(row => row.Id).Chunk(SweepRows)) {
                IQueryable<Model.Item> unmarked = Context.Item.Where(row => uids.Contains(row.Id) && row.OwnerId == 0
                    && (row.LastModified < SweepMark || row.LastModified > ahead));
                if (Context.Database.IsRelational()) {
                    marked += unmarked.ExecuteUpdate(update => update.SetProperty(row => row.LastModified, now));
                    continue;
                }
                List<Model.Item> found = unmarked.AsTracking().ToList();
                found.ForEach(row => row.LastModified = now);
                Context.SaveChanges();
                marked += found.Count;
            }
            int deleted = 0;
            foreach (long[] uids in rows.Where(row => row.LastModified >= SweepMark && row.LastModified < old).Select(row => row.Id).Chunk(SweepRows)) {
                IQueryable<Model.Item> over = Context.Item.Where(row => uids.Contains(row.Id) && row.OwnerId == 0
                    && row.LastModified >= SweepMark && row.LastModified < old);
                if (Context.Database.IsRelational()) {
                    deleted += over.ExecuteDelete();
                    continue;
                }
                List<Model.Item> found = over.AsTracking().ToList();
                Context.Item.RemoveRange(found);
                Context.SaveChanges();
                deleted += found.Count;
            }
            if (marked > 0 || deleted > 0) {
                Logger.LogInformation("Item rows without an owner: {Deleted} deleted, {Marked} new ones to go in {Days} days", deleted, marked, UnownedItemLife.Days);
            }
            return (marked, deleted);
        }

        // World start: mannequin item rows left on a cube that no longer exists (an older instance of the home deleted
        // the cube before plot saves gave such items back, or a cube removed on another channel during a put on).
        // A row counts only while its owner uid is nothing else: no cube on any plot or in a saved layout, no item
        // (a cube in storage), no mail, no character, no account. Each one is logged. Only with mail set, a row bound
        // to a character goes to that character in a system mail of its own, moved only while it is still on its old
        // owner uid. An unbound row is never mailed: the deleted cube row was its only link to a plot, so to an owner;
        // it stays, logged, for an admin. A mailed row leaves the doll group, so a second run finds it no more.
        public (int Orphaned, int Mailed) ReturnOrphanedDollItems(bool mail) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;
            List<Model.Item> rows = Context.Item.AsNoTracking()
                .Where(row => row.Group == ItemGroup.FittingDoll && row.OwnerId != 0)
                .Where(row => !Context.UgcMapCube.Any(cube => cube.Id == row.OwnerId)
                              && !Context.UgcCubeLayout.Any(cube => cube.Id == row.OwnerId)
                              && !Context.Item.Any(item => item.Id == row.OwnerId)
                              && !Context.Mail.Any(other => other.Id == row.OwnerId)
                              && !Context.Character.Any(character => character.Id == row.OwnerId)
                              && !Context.Account.Any(account => account.Id == row.OwnerId))
                .OrderBy(row => row.Id)
                .ToList();
            if (rows.Count == 0) {
                return (0, 0);
            }

            foreach (Model.Item row in rows) {
                long bound = row.Transfer?.Binding?.CharacterId ?? 0;
                Logger.LogWarning("Fitting doll item {ItemUid} ({ItemId}) is on cube {CubeUid}, which no longer exists; bound to {CharacterId}",
                    row.Id, row.ItemId, row.OwnerId, bound);
            }
            int mailed = 0;
            if (mail) {
                foreach (Model.Item row in rows) {
                    long bound = row.Transfer?.Binding?.CharacterId ?? 0;
                    if (bound == 0 || !Context.Character.Any(character => character.Id == bound)) {
                        continue;
                    }
                    if (MailOrphanedDollRow(row, bound)) {
                        mailed++;
                        Logger.LogInformation("Mailed fitting doll item {ItemUid} to {CharacterId}", row.Id, bound);
                    }
                }
            }
            Logger.LogWarning("{Count} fitting doll items are on cubes that no longer exist; {Mailed} mailed (mailing is {Mode})",
                rows.Count, mailed, mail ? "on" : "off");
            return (rows.Count, mailed);
        }

        // One orphaned row into a mail to characterId: the mail and the row commit together or not at all.
        private bool MailOrphanedDollRow(Model.Item row, long characterId) {
            try {
                using IDbContextTransaction transaction = Context.Database.BeginTransaction();
                Model.Mail mail = DollItemMail(characterId);
                Context.Mail.Add(mail);
                if (!Context.TrySaveChanges() || !MoveDollRow(row, mail.Id) || !Context.TrySaveChanges()) {
                    return false; // the transaction is rolled back when it is disposed
                }
                transaction.Commit();
                return true;
            } catch (Exception ex) {
                Logger.LogError(ex, "Failed to mail fitting doll item {ItemUid}", row.Id);
                return false;
            } finally {
                ForgetRows([row.Id]);
                Context.ChangeTracker.Clear();
            }
        }

        public bool SaveStorageInfo(long accountId, long mesos, short expand) => Step(() => WriteStorageInfo(accountId, mesos, expand));

        private bool WriteStorageInfo(long accountId, long mesos, short expand) {
            ItemStorage? info = Context.ItemStorage.Find(accountId);
            if (info == null) {
                Context.Add(new ItemStorage {
                    AccountId = accountId,
                    Meso = mesos,
                    Expand = expand,
                });
            } else {
                info.Meso = mesos;
                info.Expand = expand;
                Context.ItemStorage.Update(info);
            }

            return Context.TrySaveChanges();
        }

        // A stored config is written onto the row Find tracks. A new instance given to Update threw (another instance
        // with the same ItemUid is tracked): every save with a summoned pet whose config row existed failed, and with it
        // the save before a move (the move refused, the session ended).
        public bool SavePetConfig(long itemUid, PetConfig config) {
            Model.PetConfig row = config;
            return Step(() => WritePetConfig(itemUid, row));
        }

        private bool WritePetConfig(long itemUid, Model.PetConfig config) {
            Model.PetConfig? model = Context.PetConfig.Find(itemUid);
            if (model == null) {
                model = config;
                model.ItemUid = itemUid;

                Context.Add(model);
            } else {
                model.PotionConfigs = config.PotionConfigs;
                model.LootConfig = config.LootConfig;
                // The json columns have no value comparer: written whole.
                Context.Entry(model).State = EntityState.Modified;
            }

            return Context.TrySaveChanges();
        }

        // Converts model to item if possible, otherwise returns null.
        private Item? ToItem(Model.Item? model) {
            if (model == null) {
                return null;
            }

            return game.TryGetItemMetadata(model.ItemId, out ItemMetadata? metadata) ? game.RepairClientOptions(game.RepairEnchant(model.Convert(metadata))) : null;
        }
    }
}
