using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Packets;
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
    // writeBack: writes the caller's own rows as memory has them again after undo, for the one case that gives nothing
    // although the transaction was committed (a stack left the bag before the take); the wallets' rows go with it.
    // Without it the rows keep the change until the next session save, and a stop before that keeps it for good.
    // Not under the bag lock (the purchase save takes the account lock first, a session save then takes the bag's).
    public static StoredGift? Store(GameSession session, IReadOnlyList<Item> items, IReadOnlyList<(long Uid, int Amount)>? take = null,
            Func<GameStorage.Request, bool>? alsoSave = null, Action? afterCommit = null, Action? undo = null, Func<bool>? refused = null,
            Func<GameStorage.Request, bool>? writeBack = null) =>
        Store(session, items, out _, take, alsoSave, afterCommit, undo, refused, writeBack);

    // resetRunning: a reset being stored refused it (the caller may try again later). resetWait: how long the store waits
    // for such a reset before it is refused.
    public static StoredGift? Store(GameSession session, IReadOnlyList<Item> items, out bool resetRunning,
            IReadOnlyList<(long Uid, int Amount)>? take = null, Func<GameStorage.Request, bool>? alsoSave = null,
            Action? afterCommit = null, Action? undo = null, Func<bool>? refused = null, Func<GameStorage.Request, bool>? writeBack = null,
            TimeSpan resetWait = default) {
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
            // The items first: a gift that cannot be written leaves the take unwritten on any store. The bag's rows in
            // one write: many boxes opened together give a hundred of them.
            if (!WriteBag(session, db, items.Where(item => toBag.Contains(item) && !item.IsCurrency()).ToArray(), out Queue<Item> written)) {
                return false;
            }
            foreach (Item item in items) {
                bool fits = toBag.Contains(item);
                if (fits && item.IsCurrency()) {
                    gift.AddCurrency(item);
                    continue;
                }
                if (fits) {
                    gift.bag.Add(written.Dequeue());
                } else if (!Write(session, db, item, false, gift.bag, gift.mails)) {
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
                    gift.WriteBack(writeBack);
                    gift.Withdraw();
                }
            });
            return true;
        }, refused ?? (() => false), PutBack, out resetRunning, resetWait);
        if (!stored || !taken) {
            return null;
        }
        // After the save, which no longer holds the account lock: a quest the held counts complete stores itself.
        session.Item.Inventory.UpdateHeld(held);
        return gift;
    }

    // Store and Hand at once, for a caller with nothing to answer in between.
    public static bool Give(GameSession session, IReadOnlyList<Item> items, IReadOnlyList<(long Uid, int Amount)>? take = null,
            Func<GameStorage.Request, bool>? alsoSave = null, Action? afterCommit = null, Action? undo = null, Func<bool>? refused = null,
            Func<GameStorage.Request, bool>? writeBack = null) {
        StoredGift? gift = Store(session, items, take, alsoSave, afterCommit, undo, refused, writeBack);
        gift?.Hand();
        return gift != null;
    }

    // Uses one item for a change of the character's or account's own rows (a title, a slot, a learned skill): the change
    // and the used item are one store, or neither. Before, both waited in memory for the next session save.
    // set runs inside the store, under the account lock, and unset puts the old value back when it is refused. save
    // writes the change, the player's rows when none is given.
    public static bool UseForCharacter(GameSession session, Item item, Action set, Action unset, Func<GameStorage.Request, bool>? save = null) {
        bool isSet = false;
        bool Save(GameStorage.Request db) => save?.Invoke(db) ?? db.SavePlayer(session.Player);
        return Give(session, [], [(item.Uid, 1)], alsoSave: db => {
            isSet = true;
            set();
            return Save(db);
        }, undo: () => {
            if (isSet) {
                unset();
            }
        }, writeBack: Save);
    }

    // The answer to a use that was not stored, for the items whose use has no refusal of its own in the client.
    public static void SendNotStored(GameSession session, Item item) {
        Logger.Warning("Use of item {ItemId} ({ItemUid}) of {CharacterId} not stored, nothing used or given", item.Id, item.Uid, session.CharacterId);
        session.Send(NoticePacket.MessageBox(new InterfaceText(StringCode.s_item_err_code, item.Id.ToString())));
    }

    // A currency item gets no row of its own: a wallet's (mesos, merets, a token) is added to it here, in the
    // transaction, and an orb or the guild's funds are given by Hand as they are. Before, it had a row like any other
    // item, which Hand used up before it added to the wallet and stored that: three writes, and a session that ended
    // between them left the row in the bag, where nothing turns it into its currency.
    private void AddCurrency(Item item) {
        toHand.Add(item);
        if (AddToWallet(session, item) is var (send, back)) {
            walletPackets[item] = send;
            takeBack += back;
        }
    }

    // Adds a currency item to its wallet in memory, inside a store that writes the wallets: Send tells the player once it
    // is stored and outside it (a quest it completes stores itself), TakeBack is for a refused one. Null for an item of
    // no wallet (an orb, the guild's funds).
    internal static (Action Send, Action TakeBack)? AddToWallet(GameSession session, Item item) {
        CurrencyManager currency = session.Currency;
        if (InventoryManager.TokenOf(item.Id) is { } token) {
            CurrencyManager.Added added = currency.AddUnsent(token, item.Amount);
            return (() => currency.NotifyAdded(added), () => currency.TakeBackAdded(added));
        }
        if (item.IsMeso() || InventoryManager.IsMeret(item.Id)) {
            (long Meso, long Meret, long GameMeret) added = currency.AddUnsent(item.IsMeso() ? item.Amount : 0, item.IsMeso() ? 0 : item.Amount, 0);
            return (() => currency.NotifyAdded(added), () => currency.TakeBackAdded(added));
        }
        return null;
    }

    private static bool HasWallet(Item item) => InventoryManager.TokenOf(item.Id) != null || item.IsMeso() || InventoryManager.IsMeret(item.Id);

    // A stored row that never lies in the bag (a currency or medal item on a mail): the row used up and what it gives, the
    // wallet or the medal, are one store. False when it was refused: the row stays where it is and nothing is given.
    // Not under the bag lock.
    public static bool GiveRow(GameSession session, Item row) {
        if (row.Type.IsMedal) {
            return session.Survival.LearnMedal(row);
        }
        if (!HasWallet(row)) {
            return session.Item.Inventory.Add(row, true, commit: true);
        }
        (Action Send, Action TakeBack)? added = null;
        if (!session.TrySavePurchase(db => {
                added = AddToWallet(session, row);
                return db.SaveCurrency(session.Player) && db.SaveItems(0, row);
            }, undo: () => added?.TakeBack())) {
            Logger.Error("Item {ItemId} x{Amount}: row {Uid} not used up; not given", row.Id, row.Amount, row.Uid);
            return false;
        }
        session.Item.Inventory.CountDestroyed(row);
        added?.Send();
        return true;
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
    // together: the bag's changes are stored in one save after the last add, not one per item (an item of more than a
    // slot's worth, a furnishing and a medal still store themselves). The bag stays locked until that save, so no stack
    // that took a part leaves before it. A crash before it, or a save that fails, loses and doubles nothing: the rows
    // are the character's as Store wrote them, the stacks they joined have their old amounts, and the next session save
    // writes both.
    public void HandEach(Action<Item, Item, bool>? onGiven, bool together = false) {
        Hand(toHand.ToArray(), mails.ToArray(), onGiven, together);
        toHand.Clear();
        bag.Clear();
        mails.Clear();
    }

    // Hand for one of the items given to Store, for a caller whose items have their own places among its answers.
    public void HandOne(Item item) {
        bool IsRowOf(Item row) => ReferenceEquals(given.GetValueOrDefault(row, row), item);
        Item[] rowsOf = toHand.Where(IsRowOf).ToArray();
        Mail[] mailsOf = mails.Where(mail => mail.Items.Any(IsRowOf)).ToArray();
        Hand(rowsOf, mailsOf, null, together: false);
        toHand.RemoveAll(rowsOf.Contains);
        bag.RemoveAll(rowsOf.Contains);
        mails.RemoveAll(mailsOf.Contains);
    }

    private void Hand(Item[] toHand, Mail[] mails, Action<Item, Item, bool>? onGiven, bool together) {
        Item[] medals = toHand.Where(row => row.Type.IsMedal && row.Uid != 0).ToArray();
        toHand = toHand.Except(medals).ToArray();
        List<Item> refused;
        if (together) {
            lock (session.Item) {
                var holders = new HashSet<Item>(ReferenceEqualityComparer.Instance);
                var merged = new List<Item>();
                refused = AddRows(toHand, onGiven, holders, merged);
                session.Item.Inventory.SaveAdded(holders, merged);
            }
        } else {
            refused = AddRows(toHand, onGiven, null, null);
        }
        foreach (Item row in refused) {
            try {
                if (session.Item.MailHeldItem(row)) {
                    onGiven?.Invoke(given.GetValueOrDefault(row, row), row, true);
                    continue;
                }
                Logger.Error("Stored item {ItemId} row {Uid} went to neither bag nor mail of {CharacterId}; the next login loads it", row.Id, row.Uid, session.CharacterId);
            } catch (Exception ex) {
                Logger.Error(ex, "Stored item {ItemId} row {Uid} not mailed to {CharacterId}; the next login loads it", row.Id, row.Uid, session.CharacterId);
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
        // Each a store of its own, so outside the bag lock.
        foreach (Item medal in medals) {
            if (!GiveRow(session, medal)) {
                Logger.Error("Stored medal item {ItemId} row {Uid} of {CharacterId} not learned; the next login loads it", medal.Id, medal.Uid, session.CharacterId);
            }
        }
    }

    // Puts the rows into the bag; the ones it no longer takes are returned. With holders and merged the adds are in memory
    // only: the items that hold them now, and the rows that joined a stack whole, for SaveAdded.
    private List<Item> AddRows(Item[] toHand, Action<Item, Item, bool>? onGiven, HashSet<Item>? holders, List<Item>? merged) {
        var refused = new List<Item>();
        foreach (Item row in toHand) {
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
                bool later = holders != null && !row.Type.IsFurnishing && row.Amount <= Math.Max(1, row.Metadata.Property.SlotMax);
                bool added = session.Item.Inventory.Add(row, true, commit: !later, holder => {
                    if (later) {
                        holders!.Add(holder);
                    }
                    onGiven?.Invoke(source, holder, false);
                });
                if (!added) {
                    refused.Add(row);
                }
            } catch (Exception ex) {
                Logger.Error(ex, "Stored item {ItemId} row {Uid} not added for {CharacterId}; the next login loads it", row.Id, row.Uid, session.CharacterId);
            }
            if (holders != null && row is { Uid: not 0, Amount: 0 }) {
                merged!.Add(row);
            }
        }
        return refused;
    }

    // The items the bag takes once the plan's stacks are taken, one after the other; the others go by mail, as all do
    // for a player between fields.
    private HashSet<Item> FitsBag(IReadOnlyList<Item> items, List<(long Uid, int Amount)> plan) {
        var fits = new List<Item>();
        if (session.Field != null) {
            Dictionary<long, int> taken = plan.ToDictionary(part => part.Uid, part => part.Amount);
            // The first items the bag takes all of are found together, the ones after them one by one.
            int first = 0;
            for (int low = 1, high = items.Count, middle = high; low <= high; middle = (low + high) / 2) {
                if (session.Item.Inventory.TakesAll(items.Take(middle), taken)) {
                    first = middle;
                    low = middle + 1;
                } else {
                    high = middle - 1;
                }
            }
            fits.AddRange(items.Take(first));
            foreach (Item item in items.Skip(first)) {
                if (session.Item.Inventory.TakesAll([..fits, item], taken)) {
                    fits.Add(item);
                }
            }
        }
        return new HashSet<Item>(fits, ReferenceEqualityComparer.Instance);
    }

    // As the bag's add does it: the row may be loaded by the next login instead.
    private static void PrepareBagRow(GameSession session, Item item) {
        item.Slot = -1;
        if (item.Metadata.Limit.TransferType is TransferType.BindOnLoot) {
            item.Transfer?.Bind(session.Player.Value.Character);
        }
    }

    // Writes bag rows of the character in no slot, in one write and in items' order.
    private static bool WriteBag(GameSession session, GameStorage.Request db, Item[] items, out Queue<Item> rows) {
        rows = [];
        if (items.Length == 0) {
            return true;
        }
        foreach (Item item in items) {
            PrepareBagRow(session, item);
        }
        if (db.CreateItems(session.CharacterId, items) is not { } created || created.Count != items.Length) {
            return false;
        }
        rows = new Queue<Item>(created);
        return true;
    }

    // Writes one new item in db's transaction: a bag row of the character in no slot (added to bag), or a system mail
    // of its own that holds it (added to mails).
    internal static bool Write(GameSession session, GameStorage.Request db, Item item, bool toBag, List<Item> bag, List<Mail> mails) {
        item.Slot = -1;
        if (toBag) {
            PrepareBagRow(session, item);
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

    // Writes the wallets and the caller's rows as memory has them again, in one transaction. A failure is logged: the
    // next session save writes them then.
    private void WriteBack(Func<GameStorage.Request, bool>? callersRows) {
        bool written = false;
        try {
            using GameStorage.Request db = session.GameStorage.Context();
            db.BeginTransaction();
            written = db.SaveCurrency(session.Player) && callersRows?.Invoke(db) != false && db.Commit();
        } catch (Exception ex) {
            Logger.Error(ex, "Rows of {CharacterId} not written back", session.CharacterId);
        }
        if (!written) {
            Logger.Error("The change of {CharacterId} given up after its commit is still in the rows until the next session save", session.CharacterId);
        }
    }

    // For a caller's writeBack: the bag item as memory has it. One no longer in the bag is stored by where it went.
    public static bool WriteItemBack(GameSession session, GameStorage.Request db, Item item) {
        lock (session.Item) {
            return session.Item.Inventory.Get(item.Uid) != item || session.Item.Inventory.SaveHeld(db, item);
        }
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
