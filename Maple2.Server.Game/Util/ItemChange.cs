using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

// A paid change of an item the character holds (its options, enchant, limit break, count of changes, binding), stored
// in one transaction with its price and the bag stacks it uses up. A stop before the commit leaves the item, the price
// and the materials as they were; one after it leaves them all as the change made them. Before, the item and its price
// were written at different times.
public static class ItemChange {
    // changed: a copy of item (Item.Clone) as the change leaves it. waiting: also writes this window's result
    // (PendingItemManager), null for none. give: new items stored with it (a refund). committed and taken: the packets
    // that go out before and after the stacks' (no store may start in them). undo: puts back what the caller took in
    // memory. False when nothing was stored; everything is as before then. Not under the bag lock (StoredGift).
    public static bool Store(GameSession session, Item item, Item? changed, IReadOnlyList<(long Uid, int Amount)>? take = null,
            (PendingItemKind Kind, PendingItemResult? Result)? waiting = null, IReadOnlyList<Item>? give = null,
            Action? committed = null, Action? taken = null, Action? undo = null) {
        bool written = false;
        return StoredGift.Give(session, give ?? [], take,
            alsoSave: db => {
                if (changed != null && !Save(session, db, item, changed, take ?? [])
                    || waiting is { } row && !session.PendingItem.Save(db, row.Kind, row.Result)) {
                    return false;
                }
                db.AfterCommit(() => {
                    written = true;
                    committed?.Invoke();
                });
                return true;
            },
            afterCommit: () => {
                if (changed != null) {
                    Put(item, changed);
                }
                if (waiting is { } row) {
                    session.PendingItem.Set(row.Kind, row.Result);
                }
                taken?.Invoke();
            },
            undo: () => {
                undo?.Invoke();
                // The rows were committed, but a stack left the bag before the take (StoredGift): they are written back.
                if (written) {
                    WriteBack(session, changed != null ? item : null, waiting?.Kind);
                }
            });
    }

    // Writes the item as changed has it; memory keeps the old one until the commit. False when it is no longer held.
    // The row is written whole. An item that has a change of its own not stored yet (a gem put in or taken out, a
    // socket opened, a repackage: they and what they used up wait for the session save) takes the rest of the bag with
    // it into the transaction, so that change too is stored with its price.
    private static bool Save(GameSession session, GameStorage.Request db, Item item, Item changed, IReadOnlyList<(long Uid, int Amount)> take) {
        lock (session.Item) {
            if (!Holds(session, item)) {
                return false;
            }
            if (!db.IsStored(session.CharacterId, item)
                && !session.Item.Inventory.SaveBeside(db, take.Select(part => part.Uid).Append(item.Uid).ToHashSet())) {
                return false;
            }
            (ItemStats? stats, ItemEnchant? enchant, ItemLimitBreak? limitBreak, ItemTransfer? transfer, int changes) =
                (item.Stats, item.Enchant, item.LimitBreak, item.Transfer, item.TimeChangedOption);
            Put(item, changed);
            try {
                return db.SaveItems(session.CharacterId, item);
            } finally {
                (item.Stats, item.Enchant, item.LimitBreak, item.Transfer, item.TimeChangedOption) = (stats, enchant, limitBreak, transfer, changes);
            }
        }
    }

    private static bool Holds(GameSession session, Item item) =>
        ReferenceEquals(session.Item.Inventory.Get(item.Uid) ?? session.Item.Equips.Get(item.Uid), item);

    private static void WriteBack(GameSession session, Item? item, PendingItemKind? kind) {
        using GameStorage.Request db = session.GameStorage.Context();
        bool saved = true;
        lock (session.Item) {
            if (item != null && Holds(session, item)) {
                saved = db.SaveItems(session.CharacterId, item);
            }
        }
        if (kind is { } window) {
            saved &= session.PendingItem.Save(db, window, session.PendingItem.Get(window));
        }
        if (!saved) {
            Serilog.Log.Logger.Error("A change of item {Uid} of {CharacterId} given up after its commit is not written back", item?.Uid, session.CharacterId);
        }
    }

    // The parts of an item a change writes.
    private static void Put(Item item, Item changed) {
        item.Stats = changed.Stats;
        item.Enchant = changed.Enchant;
        item.LimitBreak = changed.LimitBreak;
        item.Transfer = changed.Transfer;
        item.TimeChangedOption = changed.TimeChangedOption;
    }
}
