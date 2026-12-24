using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

// A paid change of an item the character holds (its options, enchant, limit break, sockets and their gems, pet level and
// exp, count of changes, binding), stored in one transaction with its price and the bag stacks it uses up. A stop before
// the commit leaves the item, the price and the materials as they were; one after it leaves them all as the change made
// them. Before, the item and its price were written at different times.
public static class ItemChange {
    // changed: a copy of item (Item.Clone) as the change leaves it. waiting: also writes this window's result
    // (PendingItemManager), null for none. give: new items stored with it (a refund). committed and taken: the packets
    // that go out before and after the stacks' (no store may start in them). undo: puts back what the caller took in
    // memory. withBag: the price was used up in memory before, so the bag's other changes go in too. False when nothing
    // was stored; everything is as before then. Not under the bag lock (StoredGift).
    public static bool Store(GameSession session, Item item, Item? changed, IReadOnlyList<(long Uid, int Amount)>? take = null,
            (PendingItemKind Kind, PendingItemResult? Result)? waiting = null, IReadOnlyList<Item>? give = null,
            Action? committed = null, Action? taken = null, Action? undo = null, bool withBag = false) =>
        Store(session, changed == null ? [] : [(item, changed)], take, waiting, give, committed, taken, undo, withBag: withBag);

    // The same for several items changed at once (the two outfits of a socket transfer), or for none (a try that failed
    // and takes its price only). given: called with each given item as the bag or a mail holds it.
    public static bool Store(GameSession session, IReadOnlyList<(Item Item, Item Changed)> changes, IReadOnlyList<(long Uid, int Amount)>? take = null,
            (PendingItemKind Kind, PendingItemResult? Result)? waiting = null, IReadOnlyList<Item>? give = null,
            Action? committed = null, Action? taken = null, Action? undo = null, Action<Item>? given = null, bool withBag = false) {
        StoredGift? gift = StoredGift.Store(session, give ?? [], take,
            alsoSave: db => {
                if (!Save(session, db, changes, take ?? [], withBag)
                    || waiting is { } row && !session.PendingItem.Save(db, row.Kind, row.Result)) {
                    return false;
                }
                if (committed != null) {
                    db.AfterCommit(committed);
                }
                return true;
            },
            afterCommit: () => {
                foreach ((Item item, Item changed) in changes) {
                    Put(item, changed);
                }
                if (waiting is { } row) {
                    session.PendingItem.Set(row.Kind, row.Result);
                }
                taken?.Invoke();
            },
            undo: undo,
            writeBack: db => WriteBack(session, db, changes, waiting?.Kind));
        gift?.Hand(given);
        return gift != null;
    }

    // Writes each item as its changed copy has it; memory keeps the old one until the commit. False when one is no
    // longer held. The row is written whole. An item that has a change of its own not stored yet (a binding, a lock:
    // they wait for the session save) takes the rest of the bag with it into the transaction, so that change too is
    // stored with what it used up.
    private static bool Save(GameSession session, GameStorage.Request db, IReadOnlyList<(Item Item, Item Changed)> changes,
            IReadOnlyList<(long Uid, int Amount)> take, bool withBag) {
        lock (session.Item) {
            if (changes.Any(change => !Holds(session, change.Item))) {
                return false;
            }
            if ((withBag || changes.Any(change => !db.IsStored(session.CharacterId, change.Item)))
                && !session.Item.Inventory.SaveBeside(db, take.Select(part => part.Uid).Concat(changes.Select(change => change.Item.Uid)).ToHashSet())) {
                return false;
            }
            foreach ((Item item, Item changed) in changes) {
                Item before = Parts(item);
                Put(item, changed);
                try {
                    if (!db.SaveItems(session.CharacterId, item)) {
                        return false;
                    }
                } finally {
                    Put(item, before);
                }
            }
            return true;
        }
    }

    // In the bag, worn, or the summoned pet (it is in neither).
    private static bool Holds(GameSession session, Item item) =>
        ReferenceEquals(session.Item.Inventory.Get(item.Uid) ?? session.Item.Equips.Get(item.Uid), item)
        || ReferenceEquals(session.Pet?.Pet, item);

    // The rows were committed, but a stack left the bag before the take (StoredGift): the items still held and the
    // window's row as memory has them.
    private static bool WriteBack(GameSession session, GameStorage.Request db, IReadOnlyList<(Item Item, Item Changed)> changes, PendingItemKind? kind) {
        lock (session.Item) {
            foreach ((Item item, Item _) in changes.Where(change => Holds(session, change.Item))) {
                if (!db.SaveItems(session.CharacterId, item)) {
                    return false;
                }
            }
        }
        return kind is not { } window || session.PendingItem.Save(db, window, session.PendingItem.Get(window));
    }

    // The parts of an item a change writes.
    private static void Put(Item item, Item changed) {
        item.Stats = changed.Stats;
        item.Enchant = changed.Enchant;
        item.LimitBreak = changed.LimitBreak;
        item.Transfer = changed.Transfer;
        item.TimeChangedOption = changed.TimeChangedOption;
        item.Socket = changed.Socket;
        // In place: the summoned pet's name, bag settings and points are not a change's.
        if (item.Pet != null && changed.Pet != null) {
            (item.Pet.Level, item.Pet.Exp) = (changed.Pet.Level, changed.Pet.Exp);
        }
    }

    // The item as it is, to put back: its own objects, but a copy of the pet, which Put writes into.
    private static Item Parts(Item item) => new(item.Metadata, item.Rarity, item.Amount, initialize: false) {
        Stats = item.Stats,
        Enchant = item.Enchant,
        LimitBreak = item.LimitBreak,
        Transfer = item.Transfer,
        TimeChangedOption = item.TimeChangedOption,
        Socket = item.Socket,
        Pet = item.Pet?.Clone(),
    };
}
