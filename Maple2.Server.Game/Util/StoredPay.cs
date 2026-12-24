using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// The mesos, tokens, exp and items a completion pays, stored in one transaction with what marks it done (a dungeon's reward
// count, a duel's record): paid after that store, a crash in between left the mark without the pay.
// The amounts are named first; each answers the step that tells it (the packet, the quests and conditions, the levels),
// which the caller runs where its answers have it. Then Write, the last step of the caller's own alsoSave, stores them
// and TakeBack, the store's undo, takes them back; or AddUnstored gives them in memory alone, for a pay that nothing
// marks. A pay is given once: either way, once.
// A pay with items is stored by Store, which writes their rows in the same transaction.
public sealed class StoredPay {
    private static readonly ILogger Logger = Log.Logger.ForContext<StoredPay>();

    private readonly GameSession session;
    // Each adds a currency to the wallet, unsent, and answers what takes it back.
    private readonly List<Func<Action>> wallet = [];
    private readonly List<Action> takeBacks = [];
    private readonly List<ExperienceManager.Gain> gains = [];
    private bool gainsAdded;
    private readonly List<Item> items = [];
    // The stored rows of the items; null for a pay in memory alone.
    private StoredGift? gift;
    // The mesos in the wallet that no step has told yet.
    private long mesosUntold;

    public StoredPay(GameSession session) {
        this.session = session;
    }

    public Action Mesos(long amount, ExpMessageCode code = ExpMessageCode.s_msg_take_exp) {
        if (amount <= 0) {
            return () => { };
        }
        long added = 0;
        wallet.Add(() => {
            (long Meso, long Meret, long GameMeret) step = session.Currency.AddUnsent(amount, 0, 0);
            added = step.Meso;
            mesosUntold += added;
            return () => {
                mesosUntold -= added;
                session.Currency.TakeBackAdded(step);
            };
        });
        return () => {
            // The client shows the difference to the balance it holds, so the packet leaves out the pays still to tell.
            mesosUntold -= added;
            session.Currency.NotifyMeso(code, mesosUntold);
        };
    }

    public Action Tokens(CurrencyType type, long amount) {
        if (amount <= 0) {
            return () => { };
        }
        CurrencyManager.Added added = default;
        wallet.Add(() => {
            CurrencyManager.Added step = added = session.Currency.AddUnsent(type, amount);
            return () => session.Currency.TakeBackAdded(step);
        });
        return () => session.Currency.NotifyAdded(added);
    }

    public Action Exp(long amount, ExpMessageCode message, ExpType? prestigeType = null) =>
        Exp(session.Exp.Prepare(amount, message, prestigeType, restSpent: gains.Sum(gain => gain.RestExp)));

    public Action Exp(ExpType type, float modifier = 1f) =>
        Exp(session.Exp.Prepare(type, modifier, restSpent: gains.Sum(gain => gain.RestExp)));

    // An amount of exp as it is: no rest exp spent, no prestige exp, and paid in a design lab too (as AddStaticExp).
    public Action FixedExp(long amount) =>
        Exp(new ExperienceManager.Gain(Math.Max(0, amount), 0, ExpMessageCode.s_msg_take_exp, ExpType.none, 1m));

    // The answer puts the item into the bag, or notices its mail when the bag has no room.
    public Action Item(Item item) {
        items.Add(item);
        return () => {
            if (gift != null) {
                gift.HandOne(item);
            } else if (!session.Item.AddOrKeep(item, true)) {
                Logger.Error("Item {ItemId} x{Amount} of {CharacterId} neither added nor mailed", item.Id, item.Amount, session.CharacterId);
            }
        };
    }

    private Action Exp(ExperienceManager.Gain gain) {
        gains.Add(gain);
        return () => session.Exp.NotifyAdded(gain);
    }

    // Stores the pay with alsoSave (what marks it done) in one transaction. False when nothing was stored: undo puts the
    // caller's memory back then, under the account lock, and the pay is not in memory either. resetWait: how long it
    // waits for a reset being stored. Not under the bag lock.
    public bool Store(Func<GameStorage.Request, bool> alsoSave, Action undo, TimeSpan resetWait = default) {
        gift = StoredGift.Store(session, items, out _, alsoSave: db => alsoSave(db) && Write(db), undo: () => {
            undo();
            TakeBack();
        }, resetWait: resetWait);
        return gift != null;
    }

    // The last step of a store of the session (GameSession.TrySavePurchase, StoredGift): the wallet as a purchase
    // stores it, the exp on top of the stored character, in memory once the store is committed.
    public bool Write(GameStorage.Request db) {
        AddWallet();
        if (!db.SaveCurrency(session.Player) || !db.SaveProgress(session.Player, new ProgressGain(gains.Sum(gain => gain.Exp), gains.Sum(gain => gain.RestExp)))) {
            return false;
        }
        db.AfterCommit(AddGains);
        return true;
    }

    public void TakeBack() {
        foreach (Action takeBack in takeBacks) {
            takeBack();
        }
        takeBacks.Clear();
        if (gainsAdded) {
            gainsAdded = false;
            gains.ForEach(session.Exp.TakeBack);
        }
    }

    // In memory alone, with a save asked for soon after: what it is for is stored already or is not done again.
    public void AddUnstored() {
        AddWallet();
        AddGains();
        session.SaveSoon();
    }

    private void AddWallet() {
        foreach (Func<Action> add in wallet) {
            takeBacks.Add(add());
        }
    }

    private void AddGains() {
        gainsAdded = true;
        gains.ForEach(session.Exp.AddUnsent);
    }
}
