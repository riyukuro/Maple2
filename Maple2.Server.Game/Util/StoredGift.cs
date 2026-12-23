using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Serilog;

namespace Maple2.Server.Game.Util;

// Items given for something taken or marked (materials, a ticket, a price, a completed quest), stored in one
// transaction with it: the bag stacks taken, the currency, the caller's own rows and the rows of the items given are
// all written, or none of them. Before, the take or the mark had a store of its own and the items were written after
// it, so a crash or a failed write in between lost them with the price paid.
// Two steps. Store writes everything; a bag item is a stored row of the character then, in no slot yet, and an item
// the bag has no room for is in a system mail. Hand puts the rows into the bag (the client's packets), so the caller
// chooses their place among its answers. A session that ends between the two loses nothing: the next login loads the
// rows (InventoryManager places them, or mails what does not fit).
public sealed class StoredGift {
    private static readonly ILogger Logger = Log.Logger.ForContext<StoredGift>();

    private readonly GameSession session;
    private readonly List<Item> bag = [];
    private readonly List<Mail> mails = [];
    // The stored row (or mail attachment) of each item the caller gave.
    private readonly Dictionary<Item, Item> rows = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Item, Item> given = new(ReferenceEqualityComparer.Instance);
    // What Hand does, in the order the items were given: the bag's rows, and the currency items, which get no row.
    private readonly List<Item> toHand = [];
    // The packets of the currency items (mesos, merets, tokens) added to the wallets in the transaction.
    private readonly Dictionary<Item, Action> walletPackets = new(ReferenceEqualityComparer.Instance);
    // Takes those gains back when nothing was stored.
    private Action? takeBack;

    private StoredGift(GameSession session) {
        this.session = session;
    }

    // Null when nothing was stored: nothing is taken or given then, and the caller answers its refusal.
    // items: new items (no uid). take: the bag stacks to use up. alsoSave: the caller's own rows in the same
    // transaction, false refusing it; afterCommit puts them in memory. Currency the caller took is stored with them.
    // undo: puts the caller's memory back when nothing is given. Both run under the account lock. refused: true when
    // alsoSave's false is no failure (logged as information).
    // Not under the bag lock (the purchase save takes the account lock first, a session save then takes the bag's).
    public static StoredGift? Store(GameSession session, IReadOnlyList<Item> items, IReadOnlyList<(long Uid, int Amount)>? take = null,
            Func<GameStorage.Request, bool>? alsoSave = null, Action? afterCommit = null, Action? undo = null, Func<bool>? refused = null) =>
        Store(session, items, out _, take, alsoSave, afterCommit, undo, refused);

    // resetRunning: a reset being stored refused it (the caller may try again later).
    public static StoredGift? Store(GameSession session, IReadOnlyList<Item> items, out bool resetRunning,
            IReadOnlyList<(long Uid, int Amount)>? take = null, Func<GameStorage.Request, bool>? alsoSave = null,
            Action? afterCommit = null, Action? undo = null, Func<bool>? refused = null) {
        var gift = new StoredGift(session);
        List<(long Uid, int Amount)> plan = InventoryManager.MergeTake(take ?? []);
        HashSet<Item> toBag = gift.FitsBag(items, plan);
        bool taken = true;
        var held = new List<int>();
        void PutBack() {
            gift.TakeWalletsBack();
            undo?.Invoke();
        }
        bool stored = session.TrySavePurchase(db => {
            // The items first: a gift that cannot be written leaves the take unwritten on any store.
            foreach (Item item in items) {
                bool fits = toBag.Contains(item);
                if (fits && item.IsCurrency()) {
                    gift.AddCurrency(item);
                    continue;
                }
                if (!Write(session, db, item, fits, gift.bag, gift.mails)) {
                    return false;
                }
                Item row = fits ? gift.bag[^1] : gift.mails[^1].Items[^1];
                gift.rows[item] = row;
                gift.given[row] = item;
                if (fits) {
                    gift.toHand.Add(row);
                }
            }
            // The wallets with what the currency items gave.
            if (gift.takeBack != null && !db.SaveCurrency(session.Player)) {
                return false;
            }
            if (!session.Item.Inventory.SaveTaken(db, plan) || alsoSave != null && !alsoSave(db)) {
                return false;
            }
            // Under the account lock, so no session save between the commit and memory writes the old values.
            db.AfterCommit(() => {
                // A stack left the bag between its save and the commit (the bag lock is not held across the
                // transaction): where it went keeps it, so nothing is given for it.
                try {
                    taken = session.Item.Inventory.TakeStored(plan, held);
                } catch (Exception ex) {
                    // The take is stored: what the caller marks is set in memory all the same, or the next session save
                    // would write the old mark back.
                    Logger.Error(ex, "Stored take of {CharacterId} threw while leaving the bag", session.CharacterId);
                }
                if (taken) {
                    afterCommit?.Invoke();
                } else {
                    // First, as a withdrawal that throws (the database gone) would skip it.
                    PutBack();
                    gift.Withdraw();
                }
            });
            return true;
        }, refused ?? (() => false), PutBack, out resetRunning);
        if (!stored || !taken) {
            return null;
        }
        // After the save, which no longer holds the account lock: a quest the held counts complete stores itself.
        session.Item.Inventory.UpdateHeld(held);
        return gift;
    }

    // Store and Hand at once, for a caller with nothing to answer in between.
    public static bool Give(GameSession session, IReadOnlyList<Item> items, IReadOnlyList<(long Uid, int Amount)>? take = null,
            Func<GameStorage.Request, bool>? alsoSave = null, Action? afterCommit = null, Action? undo = null, Func<bool>? refused = null) {
        StoredGift? gift = Store(session, items, take, alsoSave, afterCommit, undo, refused);
        gift?.Hand();
        return gift != null;
    }

    // A currency item gets no row of its own: a wallet's (mesos, merets, a token) is added to it here, in the
    // transaction, and an orb or the guild's funds are given by Hand as they are. Before, it had a row like any other
    // item, which Hand used up before it added to the wallet and stored that: three writes, and a session that ended
    // between them left the row in the bag, where nothing turns it into its currency.
    private void AddCurrency(Item item) {
        toHand.Add(item);
        CurrencyManager currency = session.Currency;
        if (InventoryManager.TokenOf(item.Id) is { } token) {
            CurrencyManager.Added added = currency.AddUnsent(token, item.Amount);
            walletPackets[item] = () => currency.NotifyAdded(added);
            takeBack += () => currency.TakeBackAdded(added);
        } else if (item.IsMeso() || InventoryManager.IsMeret(item.Id)) {
            (long Meso, long Meret, long GameMeret) added = currency.AddUnsent(item.IsMeso() ? item.Amount : 0, item.IsMeso() ? 0 : item.Amount, 0);
            walletPackets[item] = () => currency.NotifyAdded(added);
            takeBack += () => currency.TakeBackAdded(added);
        }
    }

    private void TakeWalletsBack() {
        Action? added = takeBack;
        takeBack = null;
        added?.Invoke();
    }

    // The stored row of an item given to Store: its uid is the one the player's client gets, unless it joins a stack.
    // A currency item has none.
    public Item Row(Item item) => rows[item];

    // Puts the stored items into the bag and notices the mails. onAdded: called with each item that holds the gift (the
    // bag's item, a stack it joined, or the item in the mail). A row the bag no longer takes moves to a mail, and one
    // that cannot be moved stays the character's stored row for the next login.
    public void Hand(Action<Item>? onAdded = null) => HandEach(onAdded == null ? null : (_, holder, _) => onAdded(holder));

    // Hand that also names the item as the caller gave it to Store, and whether it went by mail.
    public void HandEach(Action<Item, Item, bool>? onGiven) {
        bool medals = false;
        foreach (Item row in toHand) {
            medals |= row.Type.IsMedal;
            Item source = given.GetValueOrDefault(row, row);
            try {
                if (walletPackets.TryGetValue(row, out Action? send)) {
                    send();
                    continue;
                }
                if (row.Uid == 0) {
                    session.Item.Inventory.Add(row, true);
                    continue;
                }
                if (session.Item.Inventory.Add(row, true, commit: true, onGiven == null ? null : holder => onGiven(source, holder, false))) {
                    continue;
                }
                if (session.Item.MailHeldItem(row)) {
                    onGiven?.Invoke(source, row, true);
                    continue;
                }
                Logger.Error("Stored item {ItemId} row {Uid} went to neither bag nor mail of {CharacterId}; the next login loads it", row.Id, row.Uid, session.CharacterId);
            } catch (Exception ex) {
                Logger.Error(ex, "Stored item {ItemId} row {Uid} not added for {CharacterId}; the next login loads it", row.Id, row.Uid, session.CharacterId);
            }
        }
        foreach (Mail mail in mails) {
            // The mail is stored: a World that is down, or a caller's notice that throws, does not skip the other mails.
            try {
                foreach (Item item in mail.Items) {
                    onGiven?.Invoke(given.GetValueOrDefault(item, item), item, true);
                }
                session.World.NotifyMail(session.CharacterId, mail.Id);
            } catch (Exception ex) {
                Logger.Warning(ex, "Stored mail {MailId} of {CharacterId} not noticed; the mailbox shows it", mail.Id, session.CharacterId);
            }
        }
        toHand.Clear();
        bag.Clear();
        mails.Clear();
        // A medal item used its row up and is in the survival inventory in memory only.
        if (medals) {
            session.SavePurchase(session.Survival.Save);
        }
    }

    // The items the bag takes once the plan's stacks are taken, one after the other; the others go by mail, as all do
    // for a player between fields.
    private HashSet<Item> FitsBag(IReadOnlyList<Item> items, List<(long Uid, int Amount)> plan) {
        var fits = new List<Item>();
        if (session.Field != null) {
            Dictionary<long, int> taken = plan.ToDictionary(part => part.Uid, part => part.Amount);
            foreach (Item item in items) {
                if (session.Item.Inventory.TakesAll([..fits, item], taken)) {
                    fits.Add(item);
                }
            }
        }
        return new HashSet<Item>(fits, ReferenceEqualityComparer.Instance);
    }

    // Writes one new item in db's transaction: a bag row of the character in no slot (added to bag), or a system mail
    // of its own that holds it (added to mails).
    internal static bool Write(GameSession session, GameStorage.Request db, Item item, bool toBag, List<Item> bag, List<Mail> mails) {
        item.Slot = -1;
        if (toBag) {
            // Bound as the bag's add binds it: the row may be loaded by the next login instead.
            if (item.Metadata.Limit.TransferType is TransferType.BindOnLoot) {
                item.Transfer?.Bind(session.Player.Value.Character);
            }
            if (db.CreateItem(session.CharacterId, item) is not { } row) {
                return false;
            }
            bag.Add(row);
            return true;
        }
        Mail? mail = db.CreateMail(new Mail {
            Type = MailType.System,
            ReceiverId = session.CharacterId,
            Content = "50000000", // id from string/en/systemmailcontentna.xml, as ItemManager.MailItem
        });
        if (mail == null || db.CreateItem(mail.Id, item) is not { } attached) {
            return false;
        }
        mail.Items.Add(attached);
        mails.Add(mail);
        return true;
    }

    // Takes the stored items back: the bag rows to owner 0, the mails deleted with their items.
    private void Withdraw() {
        using GameStorage.Request db = session.GameStorage.Context();
        bool withdrawn = bag.Count == 0 || db.SaveItems(0, bag.ToArray());
        foreach (Mail mail in mails) {
            withdrawn &= db.DeleteMail(mail.Id, session.CharacterId);
        }
        Logger.Error("A stack taken for {Items} left the bag of {CharacterId} before the commit; nothing given (items withdrawn: {Withdrawn})",
            string.Join(",", bag.Concat(mails.SelectMany(mail => mail.Items)).Select(item => $"{item.Id}x{item.Amount}")), session.CharacterId, withdrawn);
    }
}
