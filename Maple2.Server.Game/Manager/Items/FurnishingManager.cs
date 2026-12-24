using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using Serilog;

namespace Maple2.Server.Game.Manager.Items;

public class FurnishingManager {
    private static long _cubeIdCounter = Constant.FurnishingBaseId;
    public static long NextCubeId() => Interlocked.Increment(ref _cubeIdCounter);

    private readonly GameSession session;

    private readonly ItemCollection storage;
    private readonly ConcurrentDictionary<long, PlotCube> inventory;

    private readonly ILogger logger = Log.Logger.ForContext<FurnishingManager>();

    public FurnishingManager(GameStorage.Request db, GameSession session) {
        this.session = session;
        storage = new ItemCollection(Constant.FurnishingStorageMaxSlot);
        inventory = new ConcurrentDictionary<long, PlotCube>();

        // An account with no storage rows still loads its placed cubes (they can be picked up).
        List<Item> items = db.GetItemGroups(session.AccountId, ItemGroup.Furnishing).GetValueOrDefault(ItemGroup.Furnishing) ?? [];
        foreach (Item item in items) {
            if (storage.Add(item).Count == 0) {
                Log.Error("Failed to add furnishing:{Uid}", item.Uid);
            }
        }

        foreach (PlotCube cube in db.LoadCubesForOwner(session.AccountId)) {
            inventory[cube.Id] = cube;
        }
    }

    public void Load() {
        lock (session.Item) {
            Item[] items = storage.Where(item => item.Amount > 0).ToArray();
            session.Send(FurnishingStoragePacket.Count(items.Length));
            session.Send(FurnishingStoragePacket.StartList());
            foreach (Item item in items) {
                session.Send(FurnishingStoragePacket.Add(item));
            }
            session.Send(FurnishingStoragePacket.EndList());

            // FurnishingInventory
            session.Send(FurnishingInventoryPacket.StartList());
            foreach (PlotCube cube in inventory.Values) {
                session.Send(FurnishingInventoryPacket.Add(cube));
            }
            session.Send(FurnishingInventoryPacket.EndList());
        }
    }

    public Item? GetCube(long itemUid) {
        lock (session.Item) {
            return storage.Get(itemUid);
        }
    }

    // The cube the build tool shows in the player's hand, from the record the client sends: a furnishing the server knows,
    // with the design of the player's own piece of that uid (in storage, or placed). The sent design is not used: the
    // client's palette takes it from that same piece, and everyone near is shown it. Null for an item that is no
    // furnishing.
    public PlotCube? Held(PlotCube sent) {
        if (!session.ItemMetadata.TryGet(sent.ItemId, out ItemMetadata? metadata) || metadata.Install is null) {
            return null;
        }
        return new PlotCube(metadata, sent.Id, OwnDesign(sent.Id, sent.ItemId)) { Type = PlotCube.CubeType.Construction };
    }

    // The design of the player's own piece of that uid, in storage or placed; null when it is of another item, or none.
    public UgcItemLook? OwnDesign(long uid, int itemId) {
        if (uid == 0) {
            return null;
        }
        if (GetCube(uid) is { } item && item.Id == itemId) {
            return item.Template?.Clone();
        }
        return GetPlacedCube(uid) is { } placed && placed.ItemId == itemId ? placed.Template?.Clone() : null;
    }

    // A cube of this account placed on one of its plots (the furnishing inventory, the client's cube stock).
    public PlotCube? GetPlacedCube(long cubeUid) => inventory.GetValueOrDefault(cubeUid);

    // The pieces of an item in storage, over all its stacks.
    public long StoredAmount(int itemId) {
        lock (session.Item) {
            return storage.Where(item => item.Id == itemId).Sum(item => (long) item.Amount);
        }
    }

    public Item? GetItem(int itemId) {
        lock (session.Item) {
            return storage.FirstOrDefault(item => item.Id == itemId);
        }
    }

    // The storage stack of an item with this design (template url), one with pieces left first: a layout's cube is
    // placed from the stack of its own design.
    // taken: the pieces of each stack (by uid) a layout apply has planned to place and not taken yet.
    public Item? GetItem(int itemId, string? templateUrl, IReadOnlyDictionary<long, int>? taken = null) {
        lock (session.Item) {
            string? design = MaidRules.DesignKey(templateUrl);
            return storage.Where(item => item.Id == itemId && MaidRules.DesignKey(item.Template?.Url) == design)
                .OrderBy(item => item.Amount - (taken?.GetValueOrDefault(item.Uid) ?? 0) > 0 ? 0 : 1)
                .FirstOrDefault();
        }
    }

    /// <summary>
    /// Places a cube of the specified item uid at the requested location.
    /// If there are no amount remaining, we still keep the entry to allow reuse of the item uid.
    /// </summary>
    /// <param name="uid">Uid of the item to withdraw from</param>
    /// <param name="cube">The cube to be placed</param>
    /// <returns>Information about the withdrawn cube</returns>
    public bool TryAddCube(long uid, PlotCube cube) {
        const int amount = 1;
        lock (session.Item) {
            if (session.Field == null) {
                return false;
            }

            Item? item = storage.Get(uid);
            if (item == null || item.Id != cube.ItemId || item.Amount < amount) {
                return false;
            }

            // We do not remove item from inventory even if it hits 0
            // this allows us to preserve the uid for later.
            item.Amount -= amount;
            // The placed cube keeps the item's expiry (HeldCube's third field).
            cube.ExpiryTime = item.ExpiryTime;
            session.Send(item.Amount > 0
                ? FurnishingStoragePacket.Update(item.Uid, item.Amount)
                : FurnishingStoragePacket.Remove(item.Uid));

            if (!AddInventory(cube)) {
                logger.Fatal("Failed to add cube: {CubeId} to inventory", cube.Id);
                throw new InvalidOperationException($"Failed to add cube: {cube.Id} to inventory");
            }

            return true;
        }
    }

    // The error a buy of this row answers when the player cannot pay its price (s_ugcmap_ok when they can, or when
    // it is free).
    public UgcMapError CanPay(FurnishingShopTable.Entry furnishingShopMetadata) =>
        CanPay(furnishingShopMetadata.FurnishingTokenType, furnishingShopMetadata.Price);

    public UgcMapError CanPay(FurnishingCurrencyType type, long price) {
        if (price <= 0) {
            return UgcMapError.s_ugcmap_ok;
        }
        long negAmount = -price;
        lock (session.Item) {
            return type switch {
                FurnishingCurrencyType.Meso when session.Currency.CanAddMeso(negAmount) != negAmount =>
                    UgcMapError.s_err_ugcmap_not_enough_meso_balance,
                FurnishingCurrencyType.Meret when session.Currency.CanAddMeret(negAmount) != negAmount =>
                    UgcMapError.s_err_ugcmap_not_enough_merat_balance,
                _ => UgcMapError.s_ugcmap_ok,
            };
        }
    }

    // False with the error the edit's answer carries (s_ugcmap_ok for none) when the cube is not paid. Only the price
    // is taken: the counters a purchase raises (ReportPurchase) wait until the cube is stored, so a refunded buy
    // (RefundCube) has raised none.
    public bool PurchaseCube(FurnishingShopTable.Entry furnishingShopMetadata, out UgcMapError error) {
        error = UgcMapError.s_ugcmap_ok;
        if (!furnishingShopMetadata.Buyable) {
            return false;
        }

        if (furnishingShopMetadata.Price <= 0) {
            return true;
        }

        lock (session.Item) {
            error = CanPay(furnishingShopMetadata);
            if (error != UgcMapError.s_ugcmap_ok) {
                return false;
            }
            switch (furnishingShopMetadata.FurnishingTokenType) {
                case FurnishingCurrencyType.Meso:
                    // Checked and taken in one step: a take on another thread after CanPay made a later take throw.
                    if (!session.Currency.TryTakeMeso(furnishingShopMetadata.Price)) {
                        error = UgcMapError.s_err_ugcmap_not_enough_meso_balance;
                        return false;
                    }
                    break;
                case FurnishingCurrencyType.Meret:
                    if (!session.Currency.TryTakeMeret(furnishingShopMetadata.Price, reportSpent: false)) {
                        error = UgcMapError.s_err_ugcmap_not_enough_merat_balance;
                        return false;
                    }
                    break;
            }
        }
        return true;
    }

    // The counters of a paid purchase, once its cube is stored: the merets spent (use_merat, which the Meret setter
    // reports for other spends) and buy_cube.
    public void ReportPurchase(FurnishingShopTable.Entry furnishingShopMetadata) {
        if (!furnishingShopMetadata.Buyable || furnishingShopMetadata.Price <= 0) {
            return;
        }
        if (furnishingShopMetadata.FurnishingTokenType == FurnishingCurrencyType.Meret) {
            session.Currency.ReportMeretSpent(-furnishingShopMetadata.Price);
        }
        long mesos = HomeBuildRules.BuyCubeMesos(furnishingShopMetadata.FurnishingTokenType, furnishingShopMetadata.Price);
        if (mesos > 0) {
            session.ConditionUpdate(ConditionType.buy_cube, counter: mesos);
        }
    }

    // Gives back what PurchaseCube took for this row, when the cube paid for could not be added. The give-back is
    // not a meso or meret gain the counters and quests see (it may run inside a store), and no counter was raised for
    // the buy.
    public void RefundCube(FurnishingShopTable.Entry furnishingShopMetadata) {
        if (!furnishingShopMetadata.Buyable || furnishingShopMetadata.Price <= 0) {
            return;
        }
        lock (session.Item) {
            switch (furnishingShopMetadata.FurnishingTokenType) {
                case FurnishingCurrencyType.Meso:
                    session.Currency.ReturnMeso(furnishingShopMetadata.Price);
                    break;
                case FurnishingCurrencyType.Meret:
                    session.Currency.ReturnMeret(furnishingShopMetadata.Price);
                    break;
            }
        }
    }

    public long AddCube(HeldCube cube) => AddCube(cube, null, out _);

    // AddCube whose new storage row (created) is written in db's transaction; UndoBuy takes it back when that
    // transaction is not committed.
    public long AddCube(HeldCube cube, GameStorage.Request? db, out bool created) {
        const int amount = 1;
        created = false;
        lock (session.Item) {
            int count = storage.Count;
            long itemUid = AddStorage(cube, db, out created);
            if (itemUid == 0) {
                return 0;
            }

            // Sub-type 5 names the storage item by its uid (CSceneStateGame::OnFurnishingStorage), as KMS2 sends it.
            session.Send(FurnishingStoragePacket.Purchase(itemUid, amount));
            if (storage.Count != count) {
                session.Send(FurnishingStoragePacket.Count(storage.Count));
            }
            return itemUid;
        }
    }

    // TODO: NOTE - This should also be called for opening a furnishing box
    public long AddCube(int id) => AddCube(id, null, out _);

    // As AddCube(HeldCube, db, created).
    public long AddCube(int id, GameStorage.Request? db, out bool created) {
        const int amount = 1;
        created = false;
        lock (session.Item) {
            int count = storage.Count;
            long itemUid = AddStorage(id, db, out created);
            if (itemUid == 0) {
                return 0;
            }

            session.Send(FurnishingStoragePacket.Purchase(itemUid, amount));
            if (storage.Count != count) {
                session.Send(FurnishingStoragePacket.Count(storage.Count));
            }
            return itemUid;
        }
    }

    public long AddCube(Item item) => AddCube(item, null, out _);

    // As AddCube(HeldCube, db, created), for an item made by its caller (a furniture design, which keeps its look).
    public long AddCube(Item item, GameStorage.Request? db, out bool created) {
        created = false;
        lock (session.Item) {
            int count = storage.Count;
            long itemUid = AddStorage(item, item.Template, keepExpiry: false, db, out created);
            if (itemUid == 0) {
                return 0;
            }

            session.Send(FurnishingStoragePacket.Purchase(itemUid, item.Amount));
            if (storage.Count != count) {
                session.Send(FurnishingStoragePacket.Count(storage.Count));
            }

            return itemUid;
        }
    }

    // Whether storage takes all these cubes (UgcMapPackageRules.StorageTakes).
    // taken: as in GetItem, the pieces that will have left their stack by then.
    public bool StorageTakes(IEnumerable<UgcMapPackageRules.Stack> incoming, IReadOnlyDictionary<long, int>? taken = null) {
        lock (session.Item) {
            IEnumerable<UgcMapPackageRules.Stack> stored = taken == null
                ? storage.Select(ToStoredStack)
                : storage.Select(item => ToStoredStack(item) with { Amount = item.Amount - taken.GetValueOrDefault(item.Uid) });
            return UgcMapPackageRules.StorageTakes(stored, storage.OpenSlots, incoming);
        }
    }

    private static UgcMapPackageRules.Stack ToStack(Item item) =>
        new(item.Id, item.Template?.Url, item.Metadata.Housing?.MaidId > 0, item.Amount, item.Metadata.Property.SlotMax);

    private static UgcMapPackageRules.Stack ToStoredStack(Item item) => ToStack(item) with { Expiry = item.ExpiryTime };

    // The expiry a cube goes back to storage with (Item.KeptExpiry); null for a new item's.
    public static long? KeptExpiry(ItemMetadata metadata, long expiryTime) => Item.KeptExpiry(metadata, expiryTime);

    // A cube storage would take back (RetrieveCube), asked before it leaves the plot.
    public bool CanRetrieve(PlotCube cube) => StorageTakes([RetrievedStack(cube)]);

    // The storage piece a placed cube goes back as.
    public static UgcMapPackageRules.Stack RetrievedStack(PlotCube cube) => new(cube.ItemId, cube.Template?.Url,
        cube.Metadata.Housing?.MaidId > 0, 1, cube.Metadata.Property.SlotMax, KeptExpiry(cube.Metadata, cube.ExpiryTime));

    // Whether storage takes every piece of these furnishing items, each item's amount as TakeMailed adds it (the
    // same rule InventoryManager.Add uses: all of them or none). A furnishing item makes no second stack in storage
    // (AddStorage), so more pieces than its stack size never fit, and each piece of a maid item takes a slot; such
    // amounts are refused before they are placed one by one.
    public bool Takes(IEnumerable<Item> items) => Takes(items.Select(item => (item, item.Amount)));

    public bool Takes(Item item, int amount) => Takes([(item, amount)]);

    private bool Takes(IEnumerable<(Item Item, int Amount)> items) {
        lock (session.Item) {
            var pieces = new List<UgcMapPackageRules.Stack>();
            foreach ((Item item, int amount) in items) {
                bool maidItem = item.Metadata.Housing?.MaidId > 0;
                if (amount <= 0 || amount > (maidItem ? storage.OpenSlots : Math.Max(1, item.Metadata.Property.SlotMax))) {
                    return false;
                }
                pieces.AddRange(Enumerable.Repeat(ToStack(item) with { Amount = 1 }, amount));
            }
            return StorageTakes(pieces);
        }
    }

    // Where the cubes deleted from a plot (GameStorage.Request.SaveCubes) go back: into furnishing storage as
    // AddStorage adds them one at a time (UgcMapPackageRules.Place), and the ones storage does not take by mail to
    // characterId. Chosen here: the mailed cubes of the same item and design share an item up to its stack size
    // (one mail each); a maid cube is mailed alone, with its maid. Nothing in storage changes here (ApplyReturn does,
    // once the save went through). Null when an item cannot be made (no field).
    public CubeReturn? PlanReturn(IReadOnlyList<PlotCube> cubes, long characterId) {
        lock (session.Item) {
            Item[] stored = storage.ToArray();
            // Each cube keeps its expiry (KeptExpiry), as RetrieveCube gives it back.
            long?[] kept = cubes.Select(cube => KeptExpiry(cube.Metadata, cube.ExpiryTime)).ToArray();
            List<UgcMapPackageRules.Placement> places = UgcMapPackageRules.Place(stored.Select(ToStoredStack), storage.OpenSlots,
                cubes.Select((cube, i) => new UgcMapPackageRules.Stack(cube.ItemId, cube.Template?.Url, cube.Metadata.Housing?.MaidId > 0, 1,
                    cube.Metadata.Property.SlotMax, kept[i])));
            var plan = new CubeReturn { AccountId = session.AccountId, CharacterId = characterId };
            var joins = new Dictionary<int, (int Amount, long MaidCubeId, long? Expiry)>();
            var made = new Dictionary<int, CubeReturn.Add>();
            var mailed = new Dictionary<(int ItemId, string? Design, long? Expiry), CubeReturn.Add>();
            for (int i = 0; i < cubes.Count; i++) {
                PlotCube cube = cubes[i];
                long maidCubeId = cube.Metadata.Housing?.MaidId > 0 ? cube.Id : 0;
                UgcMapPackageRules.Placement place = places[i];
                if (place.Kind == UgcMapPackageRules.PlaceKind.Join && place.Index < stored.Length) {
                    (int amount, long maid, long? expiry) = joins.TryGetValue(place.Index, out (int, long, long?) join) ? join : (stored[place.Index].Amount, 0, null);
                    // An empty stack joined by a cube of another expiry takes it (AddStorage).
                    joins[place.Index] = (amount + 1, maidCubeId != 0 ? maidCubeId : maid, kept[i] ?? expiry);
                    continue;
                }
                if (place.Kind == UgcMapPackageRules.PlaceKind.Join) {
                    made[place.Index].Item.Amount++;
                    continue;
                }
                if (place.Kind == UgcMapPackageRules.PlaceKind.Mail && maidCubeId == 0
                    && mailed.TryGetValue((cube.ItemId, MaidRules.DesignKey(cube.Template?.Url), kept[i]), out CubeReturn.Add? share)
                    && share.Item.Amount < Math.Max(1, cube.Metadata.Property.SlotMax)) {
                    share.Item.Amount++;
                    continue;
                }

                Item? item = session.Field?.ItemDrop.CreateItem(cube.ItemId);
                if (item == null) {
                    logger.Error("Cannot make item {ItemId} to give back cube {CubeId}", cube.ItemId, cube.Id);
                    return null;
                }
                item.Amount = 1;
                if (kept[i] is { } expiryTime) {
                    item.ExpiryTime = expiryTime;
                }
                if (cube.Template != null) {
                    item.Template = cube.Template.Clone();
                }
                var add = new CubeReturn.Add(item, maidCubeId);
                if (place.Kind == UgcMapPackageRules.PlaceKind.NewStack) {
                    item.Group = ItemGroup.Furnishing;
                    made[place.Index] = add;
                    plan.NewStacks.Add(add);
                    continue;
                }
                plan.Mailed.Add(add);
                if (maidCubeId == 0) {
                    mailed[(cube.ItemId, MaidRules.DesignKey(cube.Template?.Url), kept[i])] = add;
                }
            }
            foreach ((int index, (int amount, long maidCubeId, long? expiry)) in joins) {
                plan.Joins.Add(new CubeReturn.Join(stored[index], amount, maidCubeId, expiry));
            }
            return plan;
        }
    }

    // Puts what a save of plan wrote into storage and the client: the stacks' new amounts, the new storage items,
    // the moved maids, and the deleted cubes leave the furnishing inventory.
    public void ApplyReturn(CubeReturn plan, IEnumerable<long> deletedCubes) {
        lock (session.Item) {
            int count = storage.Count;
            foreach (CubeReturn.Join join in plan.Joins) {
                int previous = join.Stack.Amount;
                join.Stack.Amount = join.Amount;
                if (join.ExpiryTime is { } expiryTime) {
                    join.Stack.ExpiryTime = expiryTime;
                }
                session.Send(previous == 0
                    ? FurnishingStoragePacket.Add(join.Stack)
                    : FurnishingStoragePacket.Update(join.Stack.Uid, join.Stack.Amount));
            }
            foreach (Item item in plan.Created) {
                if (storage.Add(item).Count <= 0) {
                    // Cannot happen: Place counted the open slots under this lock. The row is in storage at the next login.
                    logger.Error("Returned furnishing {Uid} has no storage slot", item.Uid);
                    continue;
                }
                session.Send(FurnishingStoragePacket.Add(item));
            }
            if (storage.Count != count) {
                session.Send(FurnishingStoragePacket.Count(storage.Count));
            }
            foreach (long cubeId in deletedCubes) {
                RemoveInventory(cubeId, out _);
            }
            foreach (Maid maid in plan.MovedMaids) {
                session.Send(UserMaidPacket.Add(maid));
                if (MaidRules.IsCrafting(maid)) {
                    session.Send(MaidCraftItemPacket.Add(maid));
                }
            }
            // A maid that left by mail: its cube is gone; the maid comes back when the mail is collected (TakeMailed).
            foreach (CubeReturn.Add add in plan.Mailed.Where(add => add.MaidCubeId != 0)) {
                session.Send(UserMaidPacket.Remove(add.MaidCubeId));
                session.Send(MaidCraftItemPacket.Remove(add.MaidCubeId));
            }
        }
    }

    // A furnishing item collected from mail goes into storage, all of it or none: false when storage does not take
    // every piece (the mail keeps it). A maid item takes the maid the mailed item holds (CubeReturn) along.
    // notifyNew: each stack the pieces went to is named by sub-type 5 with the pieces it took, the furnishing
    // counterpart of the bag's NotifyNew. The client reads it in CSceneStateGame::OnFurnishingStorage (mode 5,
    // @0x141715BD0) and hands it to UIItemEventDispatcher::vfunc_16, whose UIMessengerBrowser::vfunc_17 writes the
    // same "item obtained" chat line (string 0x2ba/0x2b9) the bag's mode 7 writes through vfunc_5. Without it a
    // reward, box or mail that gave furnishing went into storage with no notice.
    public bool TakeMailed(Item item, bool notifyNew = false) {
        lock (session.Item) {
            bool maidItem = item.Metadata.Housing?.MaidId > 0;
            if (!Takes(item, item.Amount)) {
                return false;
            }
            int count = storage.Count;
            long itemUid = 0;
            int amount = item.Amount;
            var added = new List<long>(amount);
            for (int i = 0; i < amount; i++) {
                Item piece = item.Clone();
                piece.Amount = 1;
                itemUid = AddStorage(piece, item.Template);
                if (itemUid == 0) {
                    // Only a failed item write gets here (Takes checked the room under the lock). The pieces
                    // already stored are taken out again, so the caller, which keeps or mails the item, does not
                    // give them twice. The rows they touched are written back now: a row AddStorage created holds
                    // its piece in the database, which a crash before the next storage save gave next to the mail.
                    logger.Error("Furnishing {ItemId} from mail did not go into storage ({Added} of {Amount})", item.Id, i, amount);
                    for (int j = added.Count - 1; j >= 0; j--) {
                        TakePiece(added[j]);
                    }
                    Item[] undone = added.Distinct().Select(uid => storage.Get(uid)).OfType<Item>().ToArray();
                    if (undone.Length > 0) {
                        using GameStorage.Request db = session.GameStorage.Context();
                        if (!db.SaveItems(session.AccountId, undone)) {
                            logger.Error("Furnishing {ItemId}: the pieces taken back were not written", item.Id);
                        }
                    }
                    if (storage.Count != count) {
                        session.Send(FurnishingStoragePacket.Count(storage.Count));
                    }
                    return false;
                }
                added.Add(itemUid);
            }
            // The stacks the pieces joined are written now, with the item's own row (a mail attachment, a bought row)
            // to owner 0 in the same save: left to the next storage save, a crash lost the pieces that joined a stack
            // (the caller wrote the row to owner 0 at once), and the row left to the caller's bag save (Add without
            // commit) gave the item twice. Not written, the pieces are taken back and the item keeps its row.
            // A maid item's maid is moved to the stored row (made at once, a maid item takes a slot of its own) before
            // the item's row goes: moved after, a crash between the two writes left the maid keyed to a dead row.
            Maid? moved = null;
            if (maidItem && item.Uid != 0) {
                using GameStorage.Request db = session.GameStorage.Context();
                moved = db.MoveMaid(item.Uid, itemUid);
            }
            Item[] joined = added.Distinct().Select(uid => storage.Get(uid)).OfType<Item>().ToArray();
            bool written;
            using (GameStorage.Request db = session.GameStorage.Context()) {
                written = db.SaveItems(session.AccountId, joined, item.Uid != 0 ? [item] : []);
            }
            if (!written) {
                logger.Error("Furnishing {ItemId}: the stacks it joined were not written, taken back", item.Id);
                // The maid goes back to the item first: taking a stored maid item back deletes its maid (RemoveItem).
                if (moved != null) {
                    using GameStorage.Request db = session.GameStorage.Context();
                    if (db.MoveMaid(itemUid, item.Uid) == null) {
                        logger.Error("Furnishing {ItemId}: maid {ItemUid} not moved back to the item", item.Id, itemUid);
                    }
                }
                for (int j = added.Count - 1; j >= 0; j--) {
                    TakePiece(added[j]);
                }
                Item[] undone = added.Distinct().Select(uid => storage.Get(uid)).OfType<Item>().ToArray();
                if (undone.Length > 0) {
                    using GameStorage.Request db = session.GameStorage.Context();
                    if (!db.SaveItems(session.AccountId, undone)) {
                        logger.Error("Furnishing {ItemId}: the pieces taken back were not written", item.Id);
                    }
                }
                if (storage.Count != count) {
                    session.Send(FurnishingStoragePacket.Count(storage.Count));
                }
                return false;
            }
            if (notifyNew) {
                foreach (IGrouping<long, long> stack in added.GroupBy(uid => uid)) {
                    session.Send(FurnishingStoragePacket.Purchase(stack.Key, stack.Count()));
                }
            }
            if (storage.Count != count) {
                session.Send(FurnishingStoragePacket.Count(storage.Count));
            }
            if (moved != null) {
                session.Send(UserMaidPacket.Add(moved));
                if (MaidRules.IsCrafting(moved)) {
                    session.Send(MaidCraftItemPacket.Add(moved));
                }
            }
            return true;
        }
    }

    // Takes one piece AddStorage put on a stored item back off it: the stack is one less, a stack of one is removed.
    private void TakePiece(long itemUid) {
        Item? stored = storage.Get(itemUid);
        if (stored == null) {
            return;
        }
        if (stored.Amount > 1) {
            stored.Amount--;
            session.Send(FurnishingStoragePacket.Update(stored.Uid, stored.Amount));
            return;
        }
        RemoveItem(itemUid);
    }

    // Returns the cube to storage: the uid of the storage item it went to, 0 when it was not in the inventory.
    // Writes the storage stack uid as it is now in db's transaction (a place's take, a pickup's return, written with
    // the cube's own row; before, the stack waited for the session's next save, so a stop before it kept the cube on
    // the plot and in storage both, or in neither).
    public bool SaveStack(GameStorage.Request db, long uid) => SaveStacks(db, [uid]);

    // SaveStack for several stacks, in one save. Refused once a store of the session ended unknown: the stacks in
    // memory may not be the stored ones (GameSession.EndUnknownStore).
    public bool SaveStacks(GameStorage.Request db, IEnumerable<long> uids) {
        if (session.StoreUnknown) {
            return false;
        }
        lock (session.Item) {
            var items = new List<Item>();
            foreach (long uid in uids) {
                if (storage.Get(uid) is not { } item) {
                    return false;
                }
                items.Add(item);
            }
            return db.SaveItems(session.AccountId, items.ToArray());
        }
    }

    // Takes back a place from the stack uid (TryAddCube) whose transaction was not committed: the cube leaves the
    // furnishing inventory and the stack gets its piece again; created: the stack was made for this place (a buy,
    // AddCube) and its row was not stored, so it goes.
    public void UndoPlace(long uid, long cubeId, bool created) {
        lock (session.Item) {
            RemoveInventory(cubeId, out _);
            Item? item = storage.Get(uid);
            if (item == null) {
                return;
            }
            if (created) {
                storage.Remove(uid, out _);
                session.Send(FurnishingStoragePacket.Remove(uid));
                session.Send(FurnishingStoragePacket.Count(storage.Count));
                return;
            }
            item.Amount += 1;
            session.Send(FurnishingStoragePacket.Update(item.Uid, item.Amount));
        }
    }

    // Takes back a buy into the stack uid (AddCube) whose transaction was not committed, when the cube was not placed.
    public void UndoBuy(long uid, bool created) {
        lock (session.Item) {
            Item? item = storage.Get(uid);
            if (item == null) {
                return;
            }
            if (created) {
                storage.Remove(uid, out _);
                session.Send(FurnishingStoragePacket.Remove(uid));
                session.Send(FurnishingStoragePacket.Count(storage.Count));
                return;
            }
            item.Amount -= 1;
            session.Send(item.Amount > 0 ? FurnishingStoragePacket.Update(item.Uid, item.Amount) : FurnishingStoragePacket.Remove(item.Uid));
        }
    }

    // Takes back a pickup into the stack uid (RetrieveCube) whose transaction was not committed: the stack gives the
    // piece back and the cube is in the furnishing inventory again.
    public void UndoRetrieve(long uid, PlotCube cube, bool created) {
        lock (session.Item) {
            UndoBuy(uid, created);
            AddInventory(cube);
        }
    }

    public long RetrieveCube(long uid) => RetrieveCube(uid, null, out _);

    // RetrieveCube whose new storage row (created) is written in db's transaction; UndoRetrieve takes it back when
    // that transaction is not committed.
    public long RetrieveCube(long uid, GameStorage.Request? db, out bool created) {
        created = false;
        lock (session.Item) {
            if (!RemoveInventory(uid, out PlotCube? cube)) {
                return 0;
            }

            long itemUid = AddStorage(cube, db, out created);
            if (itemUid == 0) {
                // The cube stays in the furnishing inventory, as a cube still placed (HousingManager asks CanRetrieve first).
                logger.Error("Failed to return cube: {CubeId} to storage", cube.Id);
                AddInventory(cube);
                return 0;
            }

            return itemUid;
        }
    }

    // A cube goes back with its expiry (KeptExpiry; the server's own, HeldCube.ReadFrom keeps none from the client),
    // not with a new item's: it joins only a stack of the same expiry, or an empty one.
    private long AddStorage(HeldCube cube, GameStorage.Request? db, out bool created) {
        created = false;
        Item? item = session.Field?.ItemDrop.CreateItem(cube.ItemId);
        if (item == null) {
            return 0;
        }

        if (KeptExpiry(item.Metadata, cube.ExpiryTime) is { } expiryTime) {
            item.ExpiryTime = expiryTime;
            return AddStorage(item, cube.Template, keepExpiry: true, db, out created);
        }
        return AddStorage(item, cube.Template, keepExpiry: false, db, out created);
    }

    private long AddStorage(int itemId, GameStorage.Request? db, out bool created) {
        created = false;
        Item? item = session.Field?.ItemDrop.CreateItem(itemId);
        if (item == null) {
            return 0;
        }

        return AddStorage(item, template: null, keepExpiry: false, db, out created);
    }

    public long AddStorage(Item item, UgcItemLook? template = null, bool keepExpiry = false) =>
        AddStorage(item, template, keepExpiry, null, out _);

    // db: the transaction a new storage row is created in (created); null for a row of its own, written at once.
    private long AddStorage(Item item, UgcItemLook? template, bool keepExpiry, GameStorage.Request? inTransaction, out bool created) {
        const int amount = 1;
        created = false;

        lock (session.Item) {
            bool maidItem = item.Metadata.Housing?.MaidId > 0;
            Item? stored = keepExpiry
                // A stack of the same expiry first, else an empty one, which takes the expiry.
                ? storage.Where(existing => MaidRules.CanJoin(existing, item.Id, template?.Url, maidItem) &&
                                            (existing.ExpiryTime == item.ExpiryTime || existing.Amount == 0))
                    .OrderBy(existing => existing.ExpiryTime == item.ExpiryTime ? 0 : 1).FirstOrDefault()
                : storage.FirstOrDefault(existing => MaidRules.CanJoin(existing, item.Id, template?.Url, maidItem));
            if (stored == null) {
                if (storage.OpenSlots <= 0) {
                    logger.Error("Furnishing storage is full, cannot add item: {ItemId}", item.Id);
                    return 0;
                }
                item.Group = ItemGroup.Furnishing;
                // A designed cube keeps its design in storage (the stack is joined by it, and a cube placed from it
                // takes it).
                if (template != null) {
                    item.Template = template.Clone();
                }
                using GameStorage.Request? own = inTransaction == null ? session.GameStorage.Context() : null;
                GameStorage.Request db = inTransaction ?? own!;
                Item? newItem = db.CreateItem(session.AccountId, item);
                if (newItem == null) {
                    return 0;
                }

                if (storage.Add(newItem).Count <= 0) {
                    db.SaveItems(0, newItem);
                    return 0;
                }

                created = true;
                session.Send(FurnishingStoragePacket.Add(newItem));
                return newItem.Uid;
            }

            if (stored.Amount + amount > item.Metadata.Property.SlotMax) {
                return 0;
            }

            int previousAmount = stored.Amount;
            stored.Amount += amount;
            // An emptied row takes the end time of the piece that joins it: a new maid kept the end time of the last one.
            if (keepExpiry || previousAmount == 0) {
                stored.ExpiryTime = item.ExpiryTime;
            }
            if (previousAmount == 0) {
                session.Send(FurnishingStoragePacket.Add(stored));
                return stored.Uid;
            }

            session.Send(FurnishingStoragePacket.Update(stored.Uid, stored.Amount));
            return stored.Uid;
        }
    }

    private bool AddInventory(PlotCube cube) {
        if (!inventory.TryAdd(cube.Id, cube)) {
            return false;
        }

        session.Send(FurnishingInventoryPacket.Add(cube));
        return true;
    }

    private bool RemoveInventory(long uid, [NotNullWhen(true)] out PlotCube? cube) {
        if (!inventory.Remove(uid, out cube)) {
            return false;
        }

        session.Send(FurnishingInventoryPacket.Remove(uid));
        return true;
    }

    public void RemoveItem(long itemUid) {
        lock (session.Item) {
            Item? item = storage.Get(itemUid);
            if (item is null) {
                return;
            }

            // A stored maid item takes its maid with it. The maid's row goes at once, so the item's emptied row is
            // stored before it: left to the next save, a crash brought the item back without its maid. Not stored,
            // the item is kept and nothing is deleted.
            bool maid = item.Metadata.Housing?.MaidId > 0;
            int previousAmount = item.Amount;
            item.Amount = 0;
            using GameStorage.Request? db = maid ? session.GameStorage.Context() : null;
            if (db != null && !db.SaveItems(session.AccountId, item)) {
                item.Amount = previousAmount;
                logger.Error("Emptied maid item {ItemUid} of {AccountId} not stored, kept", itemUid, session.AccountId);
                return;
            }

            session.Send(FurnishingStoragePacket.Remove(itemUid));
            if (db != null) {
                if (db.DeleteMaid(itemUid)) {
                    session.Send(UserMaidPacket.Remove(itemUid));
                    session.Send(MaidCraftItemPacket.Remove(itemUid)); // its craft, if any, goes too
                }
            }
        }
    }

    // A stack a save left out leaves the storage whole, also when it is empty: an empty one is filled again by the next
    // piece of its item, which would then have no row (ItemManager.TakeLeftOut).
    public bool TakeLeftOut(long itemUid) {
        lock (session.Item) {
            if (!storage.Remove(itemUid, out Item? item)) {
                return false;
            }
            if (item.Amount > 0) {
                session.Send(FurnishingStoragePacket.Remove(itemUid));
            }
            session.Send(FurnishingStoragePacket.Count(storage.Count));
            return true;
        }
    }

    public void SendStorageCount() {
        lock (session.Item) {
            session.Send(FurnishingStoragePacket.Count(storage.Count));
        }
    }

    public void Save(GameStorage.Request db) {
        lock (session.Item) {
            db.SaveItems(session.AccountId, storage.ToArray());
        }
    }
}
