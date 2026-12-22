using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// Gives back the fee of a paid design upload (Ugc mode 1) that is not confirmed (mode 3).
public static class UgcFeeRefund {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(UgcFeeRefund));

    // The session ends here (a lost connection, a quit, a channel change, a move to another server): the upload is this
    // session's, so no confirmation can finish it any more. Its fee goes back into the wallet or the bag before the
    // session's last save stores them. The fee is taken from the book first, so a confirmation that still comes (a
    // refused move plays on here) finds no paid upload and makes nothing. A coupon that could be neither put back nor
    // mailed stays in the book: the next save of the session's end tries again.
    public static void GiveBackAtLeave(GameSession session) {
        UgcPendingFee? fee = session.UgcFees.TakeBack(session.CharacterId);
        if (fee != null && !GiveBack(session, fee, leaving: true)) {
            session.UgcFees.Paid(fee);
        }
    }

    // Gives a fee back and drops what the upload staged: the item, and the banner designs of the
    // upload that have no picture, on the banner they were staged on, which may be on a field the
    // character has left (their slots stay reserved for the character).
    // leaving: the session's last save here follows (GiveBackAtLeave) and stores the wallet and the bag, so nothing is
    // stored now. False when a coupon went neither to the bag nor to the mail.
    public static bool GiveBack(GameSession session, UgcPendingFee? fee, bool leaving = false) {
        if (fee == null) {
            return true;
        }

        if (session.StagedUgcItem?.Template?.Id == fee.UgcUid) {
            session.StagedUgcItem = null;
        }
        if (session.StagedBanner != null) {
            lock (session.StagedBanner.Slots) {
                UgcRules.ClearStagedBanner(session.StagedBanner.Slots, fee.UgcUid, session.CharacterId);
            }
            session.StagedBanner = null;
        }

        if (fee.VoucherItemId != 0) {
            // The coupon taken comes back as it was: the same item, with its binding and expiry (its uid too when it
            // was a whole stack). Before, a new coupon was made (full expiry, unbound, a second row while the taken
            // one was not yet stored as gone). It comes back in a slot of its own, never merged into a stack (a stack
            // at its slot max went over it). It is stored with the bag in one save: the stack it was taken from is
            // stored lowered with it (the coupon's row alone kept the stored stack whole, one coupon more after a
            // stop). A full bag mails it with the bag.
            // Before, the stack it was taken from was kept and the amount added back to it: a stack the player had
            // stored, sold or dropped in between came back whole, under the same item as the storage's.
            Item? coupon = fee.TakenVoucher;
            if (coupon == null) {
                Logger.Error("Failed to give back design coupon {ItemId} to {CharacterId}", fee.VoucherItemId, session.CharacterId);
                return true;
            }
            if (session.Item.Inventory.PutBack([(coupon, coupon.Amount)])) {
                if (!leaving && !session.SavePurchase(save => session.Item.Inventory.Save(save))) {
                    Logger.Warning("Design coupon {ItemId} of {CharacterId} given back, its row left to the next save", fee.VoucherItemId, session.CharacterId);
                }
            } else if (!session.Item.MailWithBag(coupon)) {
                Logger.Error("Failed to give back design coupon {ItemId} to {CharacterId}", fee.VoucherItemId, session.CharacterId);
                return false;
            }
            return true;
        }
        switch (fee.Currency) {
            case MeretMarketCurrencyType.Meso:
                session.Currency.ChangeMeso(fee.Amount);
                break;
            case MeretMarketCurrencyType.Meret:
                session.Currency.ChangeMeret(fee.Amount);
                break;
            case MeretMarketCurrencyType.RedMeret:
                session.Currency.ChangeGameMeret(fee.Amount);
                break;
        }
        // The refund is stored now, as the fee is (StoreFee): a session save between the upload and here may have
        // stored the charge, and a crash before the next save kept it. A failed store is tried once more 2 s later
        // (SaveRefund), then left to the next save.
        if (!leaving && !session.SaveRefund()) {
            Logger.Warning("UGC fee refund of {UgcUid} for {CharacterId} not stored now, tried again later", fee.UgcUid, session.CharacterId);
        }
        return true;
    }
}
