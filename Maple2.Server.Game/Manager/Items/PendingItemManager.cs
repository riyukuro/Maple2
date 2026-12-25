using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Manager.Items;

// The paid results that wait for the player's choice, one per window (PendingItemKind), the card game's open picks
// (CardReverseGameHandler) and a guild's price, a donation or a rename ticket that waits for the World (GuildPrice,
// GuildDonation, GuildTicket). Read with the character and written only by the stores that make, choose or drop one,
// never by the session save: a relog, a channel change or a crash keeps them. Before, they lived in the session alone,
// and what was paid was gone with it. A result is for the item it was rolled for while the character holds that item.
// It does not go with an item that is traded, sold, stored or dismantled; it stays the character's until the window
// pays for the next one, so an item that comes back still has its choice.
public sealed class PendingItemManager {
    private readonly GameSession session;
    private readonly Dictionary<PendingItemKind, PendingItemResult> results;

    private readonly ILogger logger = Log.Logger.ForContext<PendingItemManager>();

    public PendingItemManager(GameStorage.Request db, GameSession session) {
        this.session = session;
        results = db.GetPendingItemResults(session.CharacterId).ToDictionary(result => result.Kind);
    }

    public PendingItemResult? Get(PendingItemKind kind) {
        lock (results) {
            return results.GetValueOrDefault(kind);
        }
    }

    // The item a result is for, in the bag or worn; null when the character does not hold it now.
    public Item? Held(PendingItemResult result) {
        Item? item = session.Item.Inventory.Get(result.ItemUid) ?? session.Item.Equips.Get(result.ItemUid);
        return result.IsFor(item) ? item : null;
    }

    // Writes the window's result (null: none waits any more) in a store; memory follows with Set once it is kept.
    public bool Save(GameStorage.Request db, PendingItemKind kind, PendingItemResult? result) =>
        db.SavePendingItemResult(session.CharacterId, kind, result);

    public void Set(PendingItemKind kind, PendingItemResult? result) {
        lock (results) {
            if (result == null) {
                results.Remove(kind);
            } else {
                results[kind] = result;
            }
        }
    }

    // The row as the World may have changed it since. False when it cannot be read: memory stays as it is.
    public bool Reload(PendingItemKind kind) {
        try {
            using GameStorage.Request db = session.GameStorage.Context();
            Set(kind, db.GetPendingItemResults(session.CharacterId).FirstOrDefault(result => result.Kind == kind));
            return true;
        } catch (Exception ex) {
            logger.Error(ex, "The {Kind} row of {CharacterId} is not read", kind, session.CharacterId);
            return false;
        }
    }

    // The player keeps the old options: nothing waits any more. The window expects no refusal, so a store that fails
    // leaves only the row, and the next login asks again.
    public void Drop(PendingItemKind kind) {
        if (Get(kind) == null) {
            return;
        }
        if (!session.TrySavePurchase(db => Save(db, kind, null))) {
            logger.Warning("The dropped {Kind} result of {CharacterId} is still stored; the next login asks again", kind, session.CharacterId);
        }
        Set(kind, null);
    }
}
