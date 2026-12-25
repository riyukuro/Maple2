using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// The ticket of a guild's new name (item function ChangeGuildName), as a guild's price is paid (GuildPrice): the World
// stores the name in a transaction of its own, so the ticket is taken here first, with a row that says it waits for the
// name (PendingItemKind.GuildRename). The World's transaction removes the row with the name it stores, and a give-back
// removes it with the ticket it returns. Only one of the two can: the ticket is used for a renamed guild and comes back
// otherwise, also when the World's answer is lost or the server stops in between.
// Before, the World was asked inside the store of the ticket's use: a commit that failed after the rename left the ticket,
// and a call that ran out used it whether the guild was renamed or not.
public static class GuildTicket {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(GuildTicket));

    // Takes one ticket of the stack. The one taken is a stored row without an owner, which keeps what the item holds (its
    // time, its binding) for a give-back and which the World's daily sweep removes later. False, and nothing taken, when it
    // is not stored.
    public static bool Take(GameSession session, Item item) {
        Item one = item.Clone(newRow: true);
        one.Amount = 1;
        PendingItemResult? waiting = null;
        return StoredGift.Give(session, [], [(item.Uid, 1)], alsoSave: db => {
            if (db.CreateItem(0, one) is not { } taken) {
                return false;
            }
            waiting = PendingItemResult.OfTicket(taken);
            return session.PendingItem.Save(db, waiting.Kind, waiting);
        }, afterCommit: () => session.PendingItem.Set(PendingItemKind.GuildRename, waiting));
    }

    // The World answered with the new name, so it removed the row.
    public static void Paid(GameSession session) => session.PendingItem.Set(PendingItemKind.GuildRename, null);

    // Gives back a ticket whose name the World did not store: a new row of the ticket and the waiting row's removal in one
    // store. A waiting row that is gone says that the guild was renamed after all, and the ticket stays used.
    // False when that is not stored yet: it is tried again soon and at the next field entry.
    public static bool GiveBack(GameSession session, int tries = GuildPrice.Tries) {
        const PendingItemKind kind = PendingItemKind.GuildRename;
        if (session.PendingItem.Get(kind) is not { } waiting) {
            return true;
        }
        bool renamed = false;
        bool stored = Taken(session, waiting) is { } ticket && StoredGift.Give(session, [ticket], alsoSave: db => {
            renamed = !db.TakePendingItemResult(session.CharacterId, kind, waiting.ItemUid);
            return !renamed;
        }, afterCommit: () => session.PendingItem.Set(kind, null), refused: () => renamed);
        if (renamed) {
            session.PendingItem.Set(kind, null);
            Logger.Warning("Guild rename ticket {ItemUid} of {CharacterId} stays used: the World stored the name", waiting.ItemUid, session.CharacterId);
            return true;
        }
        if (!stored) {
            Logger.Error("Guild rename ticket {ItemUid} of {CharacterId} not given back yet", waiting.ItemUid, session.CharacterId);
            GiveBackSoon(session, tries - 1);
        }
        return stored;
    }

    public static void GiveBackSoon(GameSession session, int tries = GuildPrice.Tries) =>
        GuildPrice.Soon(session, tries, () => GiveBack(session, tries));

    // The taken ticket as a new item; made from its id when its row was swept meanwhile.
    private static Item? Taken(GameSession session, PendingItemResult waiting) {
        try {
            using var db = session.GameStorage.Context();
            if (db.GetItem(waiting.ItemUid) is { } row) {
                return row.Clone(newRow: true);
            }
        } catch (Exception ex) {
            Logger.Error(ex, "Guild rename ticket {ItemUid} of {CharacterId} not read", waiting.ItemUid, session.CharacterId);
            return null;
        }
        return session.Field?.ItemDrop.CreateItem(waiting.CrystalId, waiting.Rarity);
    }
}
