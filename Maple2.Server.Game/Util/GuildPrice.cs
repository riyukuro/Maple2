using Maple2.Model.Game;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// The price of a guild. The World stores the guild in a transaction of its own, so the price cannot be in it: the price
// is taken here first, with a row that says it waits for its guild (PendingItemKind.GuildPrice). The World's
// transaction removes the row with the guild it makes, and a give-back removes it with the mesos it brings. Only one of
// the two can: a guild is paid for, or its price is given back, also when the World's answer is lost or the server stops
// in between (the next field entry then settles it).
// A donation is the same with a kind of its own (PendingItemKind.GuildDonation), but the World's transaction only marks
// the row as counted with the fund it raises: the store of the donor's reward removes it (GuildDonation).
public static class GuildPrice {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(GuildPrice));

    internal const int Tries = 3;
    // A World call that ran out may still be making the guild.
    private static readonly TimeSpan TryAgainDelay = TimeSpan.FromSeconds(2);

    // Takes the price of a guild that is about to be asked for; nothing is sent (CurrencyManager.NotifyMeso once the
    // guild is there). False, and nothing taken, when it is not stored.
    public static bool Take(GameSession session, long price, PendingItemKind kind = PendingItemKind.GuildPrice) {
        PendingItemResult waiting = PendingItemResult.OfMesos(kind, price);
        return session.TrySavePurchase(db => {
            db.AfterCommit(() => session.PendingItem.Set(waiting.Kind, waiting));
            return session.PendingItem.Save(db, waiting.Kind, waiting);
        }, undo: () => session.Currency.ReturnMeso(price, notify: false));
    }

    // The World answered with the guild, so it removed the row.
    public static void Paid(GameSession session) => session.PendingItem.Set(PendingItemKind.GuildPrice, null);

    // Gives back a price whose guild the World did not make: the wallet and the row's removal in one store. A row that is
    // gone says that the guild was made after all, and the price stays paid; a donation the World counted is rewarded.
    // sendsBefore: CurrencyManager.MesoSends from
    // before the take, when the client was not told of it (then a give-back is silent too).
    // False when that is not stored yet: the price is still taken, in memory as in the database, and it is tried again
    // soon and at the next field entry. In memory alone the mesos would be there a second time at the next login.
    public static bool GiveBack(GameSession session, long? sendsBefore = null, PendingItemKind kind = PendingItemKind.GuildPrice) => GiveBack(session, sendsBefore, kind, Tries);

    private static bool GiveBack(GameSession session, long? sendsBefore, PendingItemKind kind, int tries) {
        if (session.PendingItem.Get(kind) is not { ItemUid: var price } waiting) {
            return true;
        }
        if (waiting.Donations > 0) {
            return GuildDonation.Reward(session, tries: tries);
        }
        bool made = false;
        bool stored = session.TrySavePurchase(db => {
            made = !db.TakePendingItemResult(session.CharacterId, kind);
            if (!made) {
                db.AfterCommit(() => {
                    session.PendingItem.Set(kind, null);
                    session.Currency.ReturnMeso(price, notify: false);
                });
            }
            return made || db.SaveCurrency(session.Player, price);
        });
        if (!stored) {
            // Shown as it is until a later try: without the price.
            session.Currency.NotifyMeso();
            Logger.Error("{Kind} {Price} of {CharacterId} not given back yet", kind, price, session.CharacterId);
            GiveBackSoon(session, kind, tries - 1);
            return false;
        }
        if (made) {
            Logger.Warning("{Kind} {Price} of {CharacterId} stays paid: the World stored what it is for", kind, price, session.CharacterId);
            // Read apart from the store above, which may see the row as it was before the World's.
            if (kind != PendingItemKind.GuildDonation) {
                session.PendingItem.Set(kind, null);
            } else if (!session.PendingItem.Reload(kind)) {
                GiveBackSoon(session, kind, tries - 1);
                return false;
            }
        }
        if (made || session.Currency.MesoSends != sendsBefore) {
            session.Currency.NotifyMeso();
        }
        return !made || session.PendingItem.Get(kind) is not { Donations: > 0 } || GuildDonation.Reward(session, tries: tries);
    }

    // Later on the field's queue, while the session plays there; the next field entry does it otherwise.
    public static void GiveBackSoon(GameSession session, PendingItemKind kind = PendingItemKind.GuildPrice, int tries = Tries) =>
        Soon(session, tries, () => GiveBack(session, null, kind, tries));

    internal static void Soon(GameSession session, int tries, Action settle) {
        if (tries > 0 && session.Field is { } field && !session.StoreEndUnknown) {
            field.Scheduler.Schedule(() => {
                if (session.PlaysOn(field)) {
                    settle();
                }
            }, TryAgainDelay);
        }
    }
}
