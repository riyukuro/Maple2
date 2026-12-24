using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Items;

public class ItemManager {
    private readonly GameSession session;
    private readonly ItemStatsCalculator itemStatsCalc;
    private readonly Serilog.ILogger logger = Serilog.Log.Logger.ForContext<ItemManager>();

    // Items the player was given whose mail was not stored (MailOrKeep) or waits for the next save (MailAtNextSave).
    // Under the bag lock.
    private readonly List<OwedItem> unmailed = [];
    // The session's last mail run is over (MailKept): nothing kept from here on would be mailed. Under the bag lock.
    private bool lastMailed;

    public readonly EquipManager Equips;
    public readonly InventoryManager Inventory;
    public FurnishingManager Furnishing { get; private set; }

    public ItemManager(GameStorage.Request db, GameSession session, ItemStatsCalculator itemStatsCalc) {
        this.session = session;
        this.itemStatsCalc = itemStatsCalc;

        Equips = new EquipManager(db, session);
        Inventory = new InventoryManager(db, session, Equips.TakeOverlapping());
        Furnishing = new FurnishingManager(db, session);
    }

    public void ReInstantiateFurnishing() {
        using GameStorage.Request db = session.GameStorage.Context();
        Furnishing = new FurnishingManager(db, session);
        Furnishing.Load();
    }

    // Takes the items of uids out of wherever the session holds them (GameSession.TakeLeftOut), and tells the client.
    // A worn item goes by way of the bag; with no free slot there it stays on until a later save finds one. The worn
    // hair, face, ears and face decoration stay: a character is not shown without them.
    public void TakeLeftOut(IEnumerable<long> uids) {
        lock (session.Item) {
            foreach (long uid in uids) {
                Item? item = Inventory.Get(uid) ?? Equips.Get(uid);
                if (item != null) {
                    if (FittingDollRules.BodyPart(item.Metadata.SlotNames)) {
                        continue;
                    }
                    if (Inventory.Get(uid) == null && !(item.Badge != null ? Equips.UnequipBadge(item.Badge.Type) : Equips.Unequip(uid))) {
                        continue;
                    }
                    if (!Inventory.Remove(uid, out _)) {
                        continue;
                    }
                } else if (!Furnishing.TakeLeftOut(uid) && session.Storage?.TakeLeftOut(uid) != true && session.Pet?.TakeLeftOut(uid) != true) {
                    continue; // gone from the session since
                }
                logger.Warning("Item {Uid} taken from {CharacterId}: a save left it out", uid, session.CharacterId);
            }
        }
    }

    /// <summary>
    /// Retrieves an gear from inventory or equipment.
    /// </summary>
    /// <param name="uid">Uid of the gear to retrieve</param>
    /// <returns>Item if it exists</returns>
    public Item? GetGear(long uid) {
        Item? item = Inventory.Get(uid, InventoryType.Gear);
        return item ?? Equips.Gear.Values.FirstOrDefault(gear => gear.Uid == uid);
    }

    // The item the socket pages of the item socket dialog work on: the client lists inventory tabs 0 and 1 (gear and
    // outfit) and the equipped gear and outfits (ItemSocketRules.Inventories), so an outfit with sockets is one too.
    public Item? GetSocketItem(long uid) {
        return GetGear(uid) ?? GetOutfit(uid);
    }

    /// <summary>
    /// Retrieves an outfit from inventory or equipment.
    /// </summary>
    /// <param name="uid">Uid of the outfit to retrieve</param>
    /// <returns>Item if it exists</returns>
    public Item? GetOutfit(long uid) {
        Item? item = Inventory.Get(uid, InventoryType.Outfit);
        return item ?? Equips.Outfit.Values.FirstOrDefault(outfit => outfit.Uid == uid)
            ?? Equips.Outfit2.Values.FirstOrDefault(outfit => outfit.Uid == uid);
    }

    public void Bind(Item item) {
        if (item.Transfer?.Bind(session.Player.Value.Character) == true) {
            session.Send(ItemBindPacket.For(item, inBag: Inventory.Get(item.Uid) != null));
        }
    }

    // An item made without the player's field (a player between fields): as the field would make it.
    public Item? CreateItem(int itemId, int rarity = -1, int amount = 1) {
        return session.Field?.ItemDrop.CreateItem(itemId, rarity, amount)
            ?? ItemDropManager.Create(session.ItemMetadata, itemStatsCalc, session.TableMetadata, session.ServerTableMetadata, itemId, rarity, amount);
    }

    // Mails a result whose price is taken from the bag in memory: the mail, the item's row in it, the bag (with the
    // price taken) and the worn items are stored in one purchase save, or none of it. A mail written at once while the price waited for
    // the session save gave the result twice on a crash in between. item: a new item (no uid) or a row no bag holds
    // (made at owner 0). Not under the bag lock (the purchase save takes the account lock first).
    public bool MailWithBag(Item item) {
        Mail? mail = null;
        if (!session.TrySavePurchase(db => {
                mail = db.CreateMail(new Mail {
                    Type = MailType.System,
                    ReceiverId = session.CharacterId,
                    Content = "50000000", // id from string/en/systemmailcontentna.xml
                });
                if (mail == null) {
                    return false;
                }
                item.Group = ItemGroup.Default;
                item.Slot = -1;
                if (item.Uid == 0) {
                    Item? made = db.CreateItem(mail.Id, item);
                    if (made == null) {
                        return false;
                    }
                    item = made;
                } else if (!db.SaveItems(mail.Id, item)) {
                    return false;
                }
                Inventory.Save(db);
                Equips.Save(db);
                return true;
            })) {
            return false;
        }
        mail!.Items.Add(item);
        try {
            session.World.NotifyMail(session.CharacterId, mail.Id);
        } catch { /* ignored */ }
        return true;
    }

    // onAdded: called with the item the mail holds (for a new item, its stored row with the uid). A mail that is not
    // stored is logged with the item: false, and the item is still the caller's.
    public bool MailItem(Item item, Action<Item>? onAdded = null) {
        if (TryMailItem(new OwedItem(item, onAdded))) {
            return true;
        }
        LogNotMailed(item, "left to the caller");
        return false;
    }

    // For a new item the player was given already (a chest's drop, a quest's or an event's reward), which its caller
    // cannot take back: when the mail is not stored, the item is kept here and mailed again at each save of the session,
    // the last one at the session's end. Before, the item was lost without a word. False when it is not in the mail yet.
    public bool MailOrKeep(Item item, Action<Item>? onAdded = null) {
        lock (session.Item) {
            var owed = new OwedItem(item, onAdded);
            if (TryMailItem(owed)) {
                return true;
            }
            if (lastMailed) {
                LogNotMailed(item, "lost, the session ends");
                return false;
            }
            LogNotMailed(item, "kept, mailed again at the next save");
            unmailed.Add(owed);
            return false;
        }
    }

    // For a new item that belongs to a change of the character's whose own store was refused, so that the change waits
    // for the next save of the session: the item waits with it and its mail is a row of that save (MailWithSave). Given
    // at once, the item would be stored and the change not. False when the session's last save is over: the change is
    // not stored any more, so nor is the item.
    public bool MailAtNextSave(Item item) {
        lock (session.Item) {
            if (lastMailed) {
                return false;
            }
            unmailed.Add(new OwedItem(item, null, withSave: true));
            return true;
        }
    }

    // Whether an item waits for the session's next save (MailAtNextSave).
    internal bool WaitsForSave {
        get {
            lock (session.Item) {
                return unmailed.Any(owed => owed.WithSave);
            }
        }
    }

    // The mails of the items that wait for the session's save (MailAtNextSave), in that save's transaction: they are
    // stored with the change they belong to, or both wait for the next save. False when one is not written. One that is
    // refused in two saves is given up: the session's other rows are not kept from being stored by it.
    internal bool MailWithSave(GameStorage.Request db) {
        OwedItem[] waiting;
        lock (session.Item) {
            waiting = unmailed.Where(owed => owed.WithSave).ToArray();
        }
        foreach (OwedItem owed in waiting) {
            Mail? mail = db.CreateMail(new Mail {
                Type = MailType.System,
                ReceiverId = session.CharacterId,
                Content = "50000000", // id from string/en/systemmailcontentna.xml
            });
            owed.Item.Slot = -1;
            if (mail == null || db.CreateItem(mail.Id, owed.Item) == null) {
                bool again = ++owed.FailedSaves < 2;
                if (!again) {
                    lock (session.Item) {
                        unmailed.Remove(owed);
                    }
                }
                LogNotMailed(owed.Item, again ? "waits for the next save" : "given up, two saves could not write it");
                return false;
            }
            db.AfterCommit(() => {
                lock (session.Item) {
                    unmailed.Remove(owed);
                }
                logger.Information("Item {ItemId} rarity {Rarity} x{Amount} mailed to {CharacterId} with the save it waited for",
                    owed.Item.Id, owed.Item.Rarity, owed.Item.Amount, session.CharacterId);
                session.AfterStore(() => {
                    try {
                        session.World.NotifyMail(session.CharacterId, mail.Id);
                    } catch { /* ignored: the mail is there at the next login */ }
                });
            });
        }
        return true;
    }

    // Before a save of the session (not under its account lock). last: the session ends, an item that is still not
    // mailed is lost with it. Under the bag lock as a whole, so the last run waits for one that is still mailing and
    // tries what that one could not mail. An item that waits for the save itself is not mailed here (MailWithSave).
    internal void MailKept(bool last = false) {
        if (!last && unmailed.Count == 0) {
            return;
        }
        lock (session.Item) {
            lastMailed |= last;
            OwedItem[] kept = unmailed.Where(owed => last || !owed.WithSave).ToArray();
            unmailed.RemoveAll(kept.Contains);
            foreach (OwedItem owed in kept) {
                Item item = owed.Item;
                if (owed.WithSave) {
                    LogNotMailed(item, "not given, what it belongs to was not stored");
                } else if (TryMailItem(owed)) {
                    logger.Information("Kept item {ItemId} rarity {Rarity} x{Amount} mailed to {CharacterId}", item.Id, item.Rarity, item.Amount, session.CharacterId);
                } else if (lastMailed) {
                    LogNotMailed(item, "lost, the session ends");
                } else {
                    unmailed.Add(owed);
                }
            }
        }
    }

    private void LogNotMailed(Item item, string what) {
        logger.Error("Item {ItemId} rarity {Rarity} x{Amount} uid {Uid} not mailed to {CharacterId}: {What}",
            item.Id, item.Rarity, item.Amount, item.Uid, session.CharacterId, what);
    }

    // A new item to mail. MailId: the mail of a try that failed and could not be deleted.
    // withSave: it waits for the session's save and is stored by it (MailAtNextSave).
    private sealed class OwedItem(Item item, Action<Item>? onAdded, bool withSave = false) {
        public readonly Item Item = item;
        public readonly Action<Item>? OnAdded = onAdded;
        public readonly bool WithSave = withSave;
        public int FailedSaves;
        public long MailId;
    }

    // False only when the item is not in the mail: what goes wrong after it is stored is logged, or the item would be
    // mailed again.
    private bool TryMailItem(OwedItem owed) {
        Item? stored;
        lock (session.Item) {
            Mail? mail = null;
            try {
                using GameStorage.Request db = session.GameStorage.Context();
                // A failed write can be stored all the same (its answer was lost), and so can the item in a mail that
                // was then not deleted: that mail is looked at first. Mailed anew, the item was given twice.
                if (owed.MailId != 0) {
                    mail = db.GetMail(owed.MailId, session.CharacterId);
                }
                stored = mail?.Items.FirstOrDefault();
                if (stored == null) {
                    mail ??= db.CreateMail(new Mail {
                        Type = MailType.System,
                        ReceiverId = session.CharacterId,
                        Content = "50000000", // id from string/en/systemmailcontentna.xml
                    });
                    if (mail == null) {
                        return false;
                    }
                    owed.MailId = mail.Id;
                    owed.Item.Slot = -1;
                    stored = db.CreateItem(mail.Id, owed.Item);
                    if (stored == null) {
                        // No empty mail is left behind when the item could not be created.
                        if (DeleteFailedMail(mail.Id)) {
                            owed.MailId = 0;
                        }
                        return false;
                    }
                }
            } catch (Exception ex) {
                logger.Error(ex, "Mail of item {ItemId} to {CharacterId} failed", owed.Item.Id, session.CharacterId);
                return false;
            }

            try {
                session.World.NotifyMail(session.CharacterId, mail!.Id);
            } catch { /* ignored */ }
        }
        try {
            owed.OnAdded?.Invoke(stored);
        } catch (Exception ex) {
            logger.Error(ex, "Item {ItemId} mailed to {CharacterId}, its caller failed", stored.Id, session.CharacterId);
        }
        return true;
    }

    // Adds the item to the inventory; when the bag does not take it, it goes by mail. A new item (no uid) becomes a
    // mail row; an item that already has a row moves that row to the mail. returned: see InventoryManager.Add.
    public bool AddOrMail(Item item, bool notifyNew = false, bool commit = false, bool returned = false) {
        lock (session.Item) {
            if (Inventory.Add(item, notifyNew, commit, returned: returned)) {
                return true;
            }
            return item.Uid == 0 ? MailItem(item) : MailHeldItem(item, returned);
        }
    }

    // An item taken out of the bag (InventoryManager.Remove, a part of a stack with the character as splitOwner) for a
    // store that was refused goes back into it. Its row is still the character's, so nothing is written: a part joins
    // its stack again in memory, and the two rows are stored together (InventoryManager.SaveRows). In a bag filled
    // meanwhile it goes by mail; without that either, the next login loads it from its row.
    public void TakeBackIn(Item item) {
        lock (session.Item) {
            item.Slot = -1;
            if (!Inventory.Add(item, commit: false, returned: true) && !MailHeldItem(item, returned: true)) {
                logger.Error("Item {ItemUid} ({ItemId} x{Amount}) of {CharacterId} not back in the bag, the next login loads it", item.Uid, item.Id, item.Amount, session.CharacterId);
            }
        }
    }

    // AddOrMail for a new item its caller cannot take back or pay back: when the mail is not stored either, the item is
    // kept and mailed again (MailOrKeep). False when the player does not have it yet.
    public bool AddOrKeep(Item item, bool notifyNew = false, bool commit = false) {
        lock (session.Item) {
            return Inventory.Add(item, notifyNew, commit) || MailOrKeep(item);
        }
    }

    // Mails an item row that another owner holds (a mannequin's item): the row moves to the mail as it is.
    // returned: the player's own item on its way back; the mark on its transfer keeps it unbound when it is collected.
    // Refused once a store of the session ended unknown: that store may have given the row a new owner (a buyer, a
    // listing), and a move to the mail would take it back from there. The next login loads what the database holds.
    public bool MailHeldItem(Item item, bool returned = false) {
        lock (session.Item) {
            if (session.StoreEndUnknown) {
                LogNotMailed(item, "left as the database holds it, an earlier store ended unknown");
                return false;
            }
            using GameStorage.Request db = session.GameStorage.Context();
            Mail? mail = db.CreateMail(new Mail {
                Type = MailType.System,
                ReceiverId = session.CharacterId,
                Content = "50000000", // id from string/en/systemmailcontentna.xml
            });
            if (mail == null) {
                LogNotMailed(item, "left to the caller");
                return false;
            }

            (ItemGroup group, short slot) = (item.Group, item.Slot);
            item.Group = ItemGroup.Default;
            item.Slot = -1;
            if (returned && item.Transfer != null) {
                item.Transfer.Returned = true;
            }
            if (!db.SaveItems(mail.Id, item)) {
                // No empty mail is left behind, and the item keeps its place for its old owner.
                if (returned && item.Transfer != null) {
                    item.Transfer.Returned = false;
                }
                (item.Group, item.Slot) = (group, slot);
                DeleteFailedMail(mail.Id);
                LogNotMailed(item, "left to the caller");
                return false;
            }

            try {
                session.World.NotifyMail(session.CharacterId, mail.Id);
            } catch { /* ignored */ }
        }
        return true;
    }

    // On its own request: the failed write's changes are still tracked by the request that tried it, and its next save
    // would write them again (the item row moved to, or created for, the deleted mail).
    private bool DeleteFailedMail(long mailId) {
        using GameStorage.Request db = session.GameStorage.Context();
        if (db.DeleteMail(mailId, session.CharacterId)) {
            return true;
        }
        logger.Error("Empty mail {MailId} of {CharacterId} not deleted", mailId, session.CharacterId);
        return false;
    }

    public void Save(GameStorage.Request db) {
        Equips.Save(db);
        Inventory.Save(db);
        Furnishing.Save(db);
    }
}
