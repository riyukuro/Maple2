using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Items;

public class ItemManager {
    private readonly GameSession session;
    private readonly ItemStatsCalculator itemStatsCalc;
    private readonly Serilog.ILogger logger = Serilog.Log.Logger.ForContext<ItemManager>();

    // Items the player was given whose mail was not stored (MailOrKeep).
    private readonly List<(Item Item, Action<Item>? OnAdded)> unmailed = [];

    public readonly EquipManager Equips;
    public readonly InventoryManager Inventory;
    public FurnishingManager Furnishing { get; private set; }

    public ItemManager(GameStorage.Request db, GameSession session, ItemStatsCalculator itemStatsCalc) {
        this.session = session;
        this.itemStatsCalc = itemStatsCalc;

        Equips = new EquipManager(db, session);
        Inventory = new InventoryManager(db, session);
        Furnishing = new FurnishingManager(db, session);
    }

    public void ReInstantiateFurnishing() {
        using GameStorage.Request db = session.GameStorage.Context();
        Furnishing = new FurnishingManager(db, session);
        Furnishing.Load();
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
        if (TryMailItem(item, onAdded)) {
            return true;
        }
        LogNotMailed(item, "left to the caller");
        return false;
    }

    // For an item the player was given already (a chest's drop, a quest's or an event's reward), which its caller cannot
    // take back: when the mail is not stored, the item is kept here and mailed again at each save of the session, the
    // last one at the session's end. Before, the item was lost without a word. False when it is not in the mail yet.
    public bool MailOrKeep(Item item, Action<Item>? onAdded = null) {
        if (TryMailItem(item, onAdded)) {
            return true;
        }
        LogNotMailed(item, "kept, mailed again at the next save");
        lock (unmailed) {
            unmailed.Add((item, onAdded));
        }
        return false;
    }

    // Before a save of the session (not under its account lock). last: the session ends, an item that is still not
    // mailed is lost with it.
    internal void MailKept(bool last = false) {
        (Item Item, Action<Item>? OnAdded)[] kept;
        lock (unmailed) {
            if (unmailed.Count == 0) {
                return;
            }
            kept = unmailed.ToArray();
            unmailed.Clear();
        }
        foreach ((Item item, Action<Item>? onAdded) in kept) {
            bool mailed = false;
            try {
                mailed = TryMailItem(item, onAdded);
            } catch (Exception ex) {
                logger.Error(ex, "Mail of a kept item to {CharacterId} failed", session.CharacterId);
            }
            if (mailed) {
                logger.Information("Kept item {ItemId} rarity {Rarity} x{Amount} mailed to {CharacterId}", item.Id, item.Rarity, item.Amount, session.CharacterId);
            } else if (last) {
                LogNotMailed(item, "lost, the session ends");
            } else {
                lock (unmailed) {
                    unmailed.Add((item, onAdded));
                }
            }
        }
    }

    private void LogNotMailed(Item item, string what) {
        logger.Error("Item {ItemId} rarity {Rarity} x{Amount} uid {Uid} not mailed to {CharacterId}: {What}",
            item.Id, item.Rarity, item.Amount, item.Uid, session.CharacterId, what);
    }

    private bool TryMailItem(Item item, Action<Item>? onAdded = null) {
        lock (session.Item) {
            using GameStorage.Request db = session.GameStorage.Context();
            var mail = new Mail {
                Type = MailType.System,
                ReceiverId = session.CharacterId,
                Content = "50000000", // id from string/en/systemmailcontentna.xml
            };

            mail = db.CreateMail(mail);
            if (mail == null) {
                return false;
            }

            if (item.Uid == 0) {
                item.Slot = -1;
                Item? newAdd = db.CreateItem(mail.Id, item);
                if (newAdd == null) {
                    // No empty mail is left behind when the item could not be created.
                    DeleteFailedMail(mail.Id);
                    return false;
                }
                item = newAdd;
            }

            mail.Items.Add(item);

            try {
                session.World.NotifyMail(session.CharacterId, mail.Id);
            } catch { /* ignored */ }
        }
        onAdded?.Invoke(item);
        return true;
    }

    // Adds the item to the inventory; when the bag does not take it, it goes by mail. A new item (no uid) becomes a
    // mail row; an item that already has a row moves that row to the mail.
    public bool AddOrMail(Item item, bool notifyNew = false, bool commit = false) {
        lock (session.Item) {
            if (Inventory.Add(item, notifyNew, commit)) {
                return true;
            }
            return item.Uid == 0 ? MailItem(item) : MailHeldItem(item);
        }
    }

    // Mails an item row that another owner holds (a mannequin's item): the row moves to the mail as it is.
    public bool MailHeldItem(Item item) {
        lock (session.Item) {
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
            if (!db.SaveItems(mail.Id, item)) {
                // No empty mail is left behind, and the item keeps its place for its old owner.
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
    private void DeleteFailedMail(long mailId) {
        using GameStorage.Request db = session.GameStorage.Context();
        if (!db.DeleteMail(mailId, session.CharacterId)) {
            logger.Error("Empty mail {MailId} of {CharacterId} not deleted", mailId, session.CharacterId);
        }
    }

    public void Save(GameStorage.Request db) {
        Equips.Save(db);
        Inventory.Save(db);
        Furnishing.Save(db);
    }
}
