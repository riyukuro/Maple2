using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Model.Validators;

// The fee of an upload that Ugc mode 1 took and mode 3 has not finished yet: a voucher item or an
// amount of one currency. TakenVoucher is the one coupon taken out of the bag, an item of its own that no bag,
// storage or other stack holds (its binding and expiry kept), so a give-back puts that coupon back, not a new one.
public sealed record UgcPendingFee(long CharacterId, long UgcUid, MeretMarketCurrencyType Currency, long Amount, int VoucherItemId,
    Item? TakenVoucher = null);

// One per session. Ugc mode 0 is what the client sends when its picture upload failed
// (CUgcManager::SendUGCMode0, one byte); what the official server did with it is not proven. Here the
// fee of the character's one paid, unfinished upload is given back once. A new mode 1 gives it back
// too, since the client has one upload at a time, so a retry is paid once in total. The session's end gives it back
// as well (UgcFeeRefund.GiveBackAtLeave). Locked: that end runs on the closing thread, beside a handler that is still
// confirming when its wait ran out, and only one of the two may have the fee.
public sealed class UgcFeeBook {
    private readonly object gate = new();
    private UgcPendingFee? pending;

    // Mode 1 took the fee. The caller gives back the one before (TakeBack) first.
    public void Paid(UgcPendingFee fee) {
        lock (gate) {
            pending = fee;
        }
    }

    // The fee to give back, or null: no upload is pending, it is finished, it was given back
    // already, or it is another character's.
    public UgcPendingFee? TakeBack(long characterId) {
        lock (gate) {
            if (pending == null || pending.CharacterId != characterId) {
                return null;
            }
            UgcPendingFee fee = pending;
            pending = null;
            return fee;
        }
    }

    // Mode 3 for the upload: its fee when it is the paid, pending one, else null. Nothing is given back after it
    // here; the caller gives the fee back itself when the confirmation makes nothing.
    public UgcPendingFee? Finish(long characterId, long ugcUid) {
        lock (gate) {
            if (pending == null || pending.CharacterId != characterId || pending.UgcUid != ugcUid) {
                return null;
            }
            UgcPendingFee fee = pending;
            pending = null;
            return fee;
        }
    }
}
