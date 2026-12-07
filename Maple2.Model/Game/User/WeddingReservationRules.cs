using Maple2.Model.Enum;
using Maple2.Model.Error;

namespace Maple2.Model.Game;

// The cancel (Wedding 0x10) and the change (0x14) of a reserved hall. The client tests these before it sends
// (WeddingProxy::CheckReservationCancel and CheckReservationChange, weddingproxy.cpp:574 and :589); the server
// repeats them on the stored hall.
public static class WeddingReservationRules {
    // The no-refund cancel box (Wedding 0x11) the client opens for these two reasons only
    // (WeddingManager::OnReservationChangeRequest, weddingmanager.cpp:617): the partner declined, or the partner
    // is not there to be asked.
    public const WeddingError NoRefundDeclined = WeddingError.decline_reservation_cancel;
    public const WeddingError NoRefundNoPartner = WeddingError.s_wedding_result_err_same_field;

    // Only the engaged couple (0x23), not from promiseLimitDays (WeddingPromiseLimitDay) after the engagement on
    // (0x29, the client's CheckBase, weddingproxy.cpp:531), only the partner who reserved (0x3e), and not from
    // modifyLimitHours (WeddingHallModifyLimitHour) before the ceremony on (0x2a).
    public static WeddingError CheckEdit(MaritalStatus status, long engagedTime, long reserverId, long characterId, long ceremonyTime, long now,
                                         int promiseLimitDays, int modifyLimitHours) {
        if (status != MaritalStatus.Engaged) {
            return WeddingError.s_wedding_result_err_only_promise_user;
        }
        if (now >= engagedTime + promiseLimitDays * 86400L) {
            return WeddingError.s_wedding_result_late_promise_time;
        }
        if (reserverId != characterId) {
            return WeddingError.s_wedding_result_only_booking_character;
        }
        if (now >= ceremonyTime - modifyLimitHours * 3600L) {
            return WeddingError.s_wedding_result_late_wedding_reserve_modify_time;
        }
        return WeddingError.none;
    }

    // A new reservation (Wedding 0x0D), as the client tests it before it opens the bill (WeddingManager::CanVisit,
    // weddingmanager.cpp:1061, WeddingProxy::CheckBase and CheckVisit, weddingproxy.cpp:531 and :545): only the
    // engaged couple (0x23), not from promiseLimitDays (WeddingPromiseLimitDay) after the engagement on (0x29), not
    // while the hall already reserved is still ahead (0x2b; heldTime is its ceremony time, 0 for none), and a
    // ceremony at least modifyLimitHours (WeddingHallModifyLimitHour) away (0x36, which a time of 0 fails too).
    public static WeddingError CheckReserve(MaritalStatus status, long engagedTime, long heldTime, long ceremonyTime, long now, int promiseLimitDays, int modifyLimitHours) {
        if (status != MaritalStatus.Engaged) {
            return WeddingError.s_wedding_result_err_only_promise_user;
        }
        if (now >= engagedTime + promiseLimitDays * 86400L) {
            return WeddingError.s_wedding_result_late_promise_time;
        }
        if (HoldsReservation(heldTime, now)) {
            return WeddingError.s_wedding_result_already_reservation;
        }
        if (ceremonyTime < now + modifyLimitHours * 3600L) {
            return WeddingError.s_wedding_result_early_wedding_reserve;
        }
        return WeddingError.none;
    }

    // The schedule page the reservation and its change pick the time from (FUN_140fe3c40,
    // uiweddinghallreservationpageschedule.cpp:253) opens hours from 4 hours ahead up to 7 days after the engagement
    // (only the engaged couple reserves or changes, so up to 7 days from now). A time already past or more than
    // MaxDaysAhead away is never sent, and is refused before the hall's time is looked up: an epoch out of the date
    // range threw there. The change is not held to the modify limit: the client's change test
    // (WeddingProxy::CheckReservationChange) does not look at the new time, and the page's first open hour starts up
    // to an hour short of the 4 and draws nearer while the dialog stays open.
    public const int MaxDaysAhead = 8;

    public static WeddingError CheckTime(long ceremonyTime, long now) {
        if (ceremonyTime < now) {
            return WeddingError.s_wedding_result_early_wedding_reserve;
        }
        if (ceremonyTime > now + MaxDaysAhead * 86400L) {
            return WeddingError.s_wedding_result_late_promise_time;
        }
        return WeddingError.none;
    }

    // The client refuses a new reservation only while the reserved ceremony is still ahead (CheckVisit: a ticket
    // time that is not 0 and later than now); the hall of a ceremony whose time has passed can be reserved anew.
    public static bool HoldsReservation(long heldTime, long now) {
        return heldTime != 0 && heldTime > now;
    }

    // A change to the hall, time and public flag already reserved: the client's 0x2c.
    public static bool SameReservation(WeddingHall current, WeddingHall wanted) {
        return current.PackageId == wanted.PackageId && current.PackageHallId == wanted.PackageHallId &&
               current.CeremonyTime == wanted.CeremonyTime && current.Public == wanted.Public;
    }
}
