using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Util;

// The mesos, tokens and exp a completion pays, stored in one transaction with what marks it done (a dungeon's reward
// count, a duel's record): paid after that store, a crash in between left the mark without the pay.
// The amounts are named first; each answers the step that tells it (the packet, the quests and conditions, the levels),
// which the caller runs where its answers have it. Then Write, the last step of the caller's own alsoSave, stores them
// and TakeBack, the store's undo, takes them back; or AddUnstored gives them in memory alone, for a pay that nothing
// marks. A pay is given once: either way, once.
public sealed class StoredPay {
    private readonly GameSession session;
    // Each adds a currency to the wallet, unsent, and answers what takes it back.
    private readonly List<Func<Action>> wallet = [];
    private readonly List<Action> takeBacks = [];
    private readonly List<ExperienceManager.Gain> gains = [];
    private bool gainsAdded;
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

    private Action Exp(ExperienceManager.Gain gain) {
        gains.Add(gain);
        return () => session.Exp.NotifyAdded(gain);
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
