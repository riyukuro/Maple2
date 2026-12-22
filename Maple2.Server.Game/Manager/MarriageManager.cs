using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Sync;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Serilog;

namespace Maple2.Server.Game.Manager;

public sealed class MarriageManager {
    private readonly GameSession session;

    public Marriage Marriage;
    public WeddingHall WeddingHall;
    private readonly CancellationTokenSource tokenSource;

    public MarriagePartner Partner => session.CharacterId == Marriage.Partner1.CharacterId ? Marriage.Partner2 : Marriage.Partner1;

    // The new hall reservation (Wedding 0x0D, answered with 0x0E) this player was asked to agree to, the partner
    // who sent it, and the coupon that partner pays with (0 for merets). The coupon goes with the ask: it was kept on
    // the one who reserved, set before the partner was found, so a refused ask left it for the next one.
    public WeddingHall? UnconfirmedReservation;
    private long reservationAskedBy;
    private long reservationCouponUid;
    // The partner who asked this player to agree to a change (Wedding 0x14, answered with 0x15) or to a cancel
    // (0x10, answered with 0x12), and the hall asked about: only that ask, on that hall, is answered. The changed
    // hall is kept apart from a 0x0D ask.
    private WeddingHall? changeReservation;
    private long changeAskedBy;
    private long changeAskedHall;
    private long cancelAskedBy;
    private long cancelAskedHall;
    // The hall whose no-refund cancel box (0x11) is open on this player's client, 0 for none.
    private long noRefundHall;

    private readonly ILogger logger = Log.Logger.ForContext<MarriageManager>();

    public MarriageManager(GameSession session) {
        this.session = session;
        tokenSource = new CancellationTokenSource();
        using GameStorage.Request db = session.GameStorage.Context();
        Marriage = db.GetMarriage(session.CharacterId) ?? Marriage.Default;
        Marriage.Exp = GetExp();

        WeddingHall = db.GetWeddingHall(Marriage) ?? WeddingHall.Default;
    }

    // A proposal waiting for its answer. The proposer keeps the target's character id, the target keeps
    // the proposer's. Both sides are set together and cleared together: on the answer, on the proposer's
    // cancel, when either player leaves the field (also run on disconnect), and after the timeout.
    private static readonly object ProposalLock = new();
    // The target's answer box sends answer 6 (no answer) by itself after 20 s, which ends the proposal;
    // the 30 s timeout only covers a client that never sends it.
    private const long ProposalTimeoutMs = 30000;
    private long proposalTo;
    private long proposalFrom;
    private long proposalExpireTick;

    // Stores the proposal on both players. False when either already has one waiting.
    public bool BeginProposal(FieldPlayer target) {
        MarriageManager other = target.Session.Marriage;
        lock (ProposalLock) {
            ExpireProposal();
            other.ExpireProposal();
            if (proposalTo != 0 || proposalFrom != 0 || other.proposalTo != 0 || other.proposalFrom != 0) {
                return false;
            }
            long expireTick = Environment.TickCount64 + ProposalTimeoutMs;
            proposalTo = target.Value.Character.Id;
            proposalExpireTick = expireTick;
            other.proposalFrom = session.CharacterId;
            other.proposalExpireTick = expireTick;
            return true;
        }
    }

    // Ends the proposal this player sent to the target. False when there is no such proposal waiting.
    public bool EndProposalTo(FieldPlayer target) {
        MarriageManager other = target.Session.Marriage;
        lock (ProposalLock) {
            ExpireProposal();
            if (proposalTo == 0 || proposalTo != target.Value.Character.Id || other.proposalFrom != session.CharacterId) {
                return false;
            }
            proposalTo = 0;
            other.proposalFrom = 0;
            return true;
        }
    }

    // Drops any proposal this player is part of, on both sides (field leave and disconnect). The other
    // player is found by character id among this channel's sessions, so it does not matter which field
    // either is on now; a player who moved to another channel lost the record with that move.
    // The couple message of this player: stored, saved and shown to both partners.
    // A partner on this channel gets the change itself; one on another channel reads the marriage again.
    public void SetCoupleMessage(string message) {
        if (!CoupleMessageRule.Apply(Marriage, session.CharacterId, message)) {
            return;
        }

        // Only this player's column is written, and both messages are then read back: the copy held here is
        // stale when the partner changed theirs on another channel.
        bool saved;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            saved = db.SaveCoupleMessage(Marriage.Id, session.CharacterId, CoupleMessageRule.Clean(message));
            Marriage? fresh = db.GetMarriage(session.CharacterId);
            if (fresh != null) {
                CoupleMessageRule.Merge(Marriage, fresh);
            }
        }
        // A stored message of a married partner: the coupleMessage row's exp (KR 5, limit day) in this partner's line
        // (s_wedding_dialog_exp_2 and _3, "couple message written"), once a calendar day. Both partners read the
        // marriage again then.
        if (saved && MarriageExpRules.CountsWeddingExp(Marriage.Status)
            && session.TableMetadata.WeddingTable.Rewards.TryGetValue(MarriageExpType.coupleMessage, out WeddingReward? reward)
            && AddRewardExp(MarriageExpRules.CoupleMessage, reward, DateTime.Now)) {
            Reload();
            ReloadPartner(Partner.CharacterId);
            return;
        }
        session.Send(WeddingPacket.UpdateMarriage(Marriage));

        long partnerId = Partner.CharacterId;
        if (partnerId != 0 && session.FindSession(partnerId, out GameSession? partnerSession)) {
            Marriage other = partnerSession.Marriage.Marriage;
            if (CoupleMessageRule.Apply(other, session.CharacterId, message)) {
                partnerSession.Send(WeddingPacket.UpdateMarriage(other));
            }
        } else if (saved) {
            ReloadPartner(partnerId);
        }
    }

    // Ugc 12: the wedding profile picture the web server stored for this player (upload kind 10). Only a married
    // couple can upload it (the client's own test, CUgcViewerWeddingProfile::vfunc_3, and the web server's), and only
    // a path of this character's folder is stored. The player gets the marriage and Wedding 35 (the dialog shows the
    // picture); the partner gets the marriage, on another channel by reading it again.
    public void SetWeddingProfile(string path) {
        if (Marriage.Status != MaritalStatus.Married || !UgcRules.WeddingProfilePathValid(path, session.CharacterId)) {
            return;
        }

        using (GameStorage.Request db = session.GameStorage.Context()) {
            if (!db.SaveWeddingProfile(Marriage.Id, session.CharacterId, path)) {
                return;
            }
            CoupleMessageRule.ApplyProfile(Marriage, session.CharacterId, path);
            Marriage? fresh = db.GetMarriage(session.CharacterId);
            if (fresh != null) {
                CoupleMessageRule.Merge(Marriage, fresh);
            }
        }
        session.Send(WeddingPacket.UpdateMarriage(Marriage));
        session.Send(WeddingPacket.OwnProfile());

        long partnerId = Partner.CharacterId;
        if (partnerId != 0 && session.FindSession(partnerId, out GameSession? partnerSession)) {
            Marriage other = partnerSession.Marriage.Marriage;
            if (CoupleMessageRule.ApplyProfile(other, session.CharacterId, path)) {
                partnerSession.Send(WeddingPacket.UpdateMarriage(other));
            }
        } else {
            ReloadPartner(partnerId);
        }
    }

    // A married partner's game entry: the attendance row's exp (KR 5, limit day) in this partner's line of the exp log
    // (s_wedding_dialog_exp_4 and _5, "game entry"), once a calendar day (MarriageExpRules.Due, stored under the row's
    // lock). Tried at the first field entry of each day of the session; the partner reads the marriage again.
    private DateTime attendTried;

    private void Attend() {
        DateTime now = DateTime.Now;
        if (attendTried.Date == now.Date || Marriage.Id == 0 || !MarriageExpRules.CountsWeddingExp(Marriage.Status)
            || !session.TableMetadata.WeddingTable.Rewards.TryGetValue(MarriageExpType.attendance, out WeddingReward? reward)) {
            return;
        }
        attendTried = now;
        if (!AddRewardExp(MarriageExpRules.Attendance, reward, now)) {
            return;
        }
        ReadAgain();
        ReloadPartner(Partner.CharacterId);
    }

    // A reward row's entry in this player's line (line), stored as MarriageExpRules.Due allows.
    private bool AddRewardExp(Func<long, long, MarriageExpType> line, WeddingReward reward, DateTime now) {
        using GameStorage.Request db = session.GameStorage.Context();
        return db.AddMarriageExp(Marriage.Id, session.CharacterId, line, reward.Amount, reward.Limit, now);
    }

    // The marriage read again without sending it (the caller sends it); a read that fails keeps the copy held.
    private void ReadAgain() {
        using (GameStorage.Request db = session.GameStorage.Context()) {
            Marriage? fresh = db.GetMarriage(session.CharacterId);
            if (fresh != null) {
                Marriage = fresh;
            }
        }
        Marriage.Exp = GetExp();
    }

    // A completed wedding mission (quest weddingExp): this player's entry in the marriage's exp log, shown to both
    // partners. Nothing for a player whose marriage does not count it (MarriageExpRules.CountsWeddingExp).
    public void AddWeddingMissionExp(long amount) {
        if (amount <= 0 || Marriage.Id == 0 || !MarriageExpRules.CountsWeddingExp(Marriage.Status)) {
            return;
        }

        using (GameStorage.Request db = session.GameStorage.Context()) {
            if (!db.AddWeddingMissionExp(Marriage.Id, session.CharacterId, amount, DateTime.Now)) {
                return;
            }
        }
        Reload();
        ReloadPartner(Partner.CharacterId);
    }

    // A Blessing Charm (function WeddingExpItem): the weddingExpItem reward row's exp in this player's line of the
    // marriage's exp log. False, and the charm is kept, for a player whose marriage does not count it or whose last
    // use is younger than the row's limit (MarriageExpRules.Cooldown). The exp and the charm's bag row (charmUid, as
    // the take leaves it) are stored in one transaction, the bag at the commit. Before, the exp was stored at once and
    // the charm taken in memory only, left to the next session save: a crash in between kept the charm for another
    // use once the cooldown was over. Not under the bag lock: a session save takes the account lock, then the bag's.
    public bool UseWeddingExpItem(long charmUid) {
        if (Marriage.Id == 0 || !MarriageExpRules.CountsWeddingExp(Marriage.Status)
            || !session.TableMetadata.WeddingTable.Rewards.TryGetValue(MarriageExpType.weddingExpItem, out WeddingReward? reward)
            || reward.Amount <= 0) {
            return false;
        }

        long marriageId = Marriage.Id;
        bool refused = false;
        if (!session.TrySavePurchase(db => {
                // The exp first, so a use the cooldown refuses has written nothing.
                if (!db.AddWeddingExpItem(marriageId, session.CharacterId, reward.Amount, MarriageExpRules.Cooldown(reward.Limit), DateTime.Now)) {
                    refused = true;
                    return false;
                }
                if (!session.Item.Inventory.SaveConsumed(db, charmUid, 1)) {
                    return false;
                }
                db.AfterCommit(() => {
                    if (!session.Item.Inventory.ConsumeStored(charmUid, 1)) {
                        logger.Error("Blessing charm {ItemUid} of {CharacterId}: stored as used but not taken from the bag", charmUid, session.CharacterId);
                    }
                });
                return true;
            }, () => refused, out _)) {
            return false;
        }
        Reload();
        ReloadPartner(Partner.CharacterId);
        return true;
    }

    public void ClearProposal() {
        lock (ProposalLock) {
            long partnerId = proposalTo != 0 ? proposalTo : proposalFrom;
            if (partnerId != 0 && session.FindSession(partnerId, out GameSession? partnerSession)) {
                MarriageManager other = partnerSession.Marriage;
                if (other.proposalTo == session.CharacterId) other.proposalTo = 0;
                if (other.proposalFrom == session.CharacterId) other.proposalFrom = 0;
            }
            proposalTo = 0;
            proposalFrom = 0;
            divorceAskFrom = 0;
        }
    }

    // Both sides of a proposal carry the same expiry, so each side drops its own record.
    private void ExpireProposal() {
        if ((proposalTo != 0 || proposalFrom != 0) && Environment.TickCount64 >= proposalExpireTick) {
            proposalTo = 0;
            proposalFrom = 0;
        }
    }

    public void Load() {
        CheckEngagementExpiration();
        CheckMarriageHallExpiration();
        CheckDivorceExpiration();
        Attend();
        session.Send(WeddingPacket.UpdateMarriage(Marriage));
        session.Send(WeddingPacket.UpdateHall(WeddingHall));
        // The client keeps a ticket until it is told to drop it, so a field entry clears its list first: a ticket
        // of a hall that ended, was cancelled or is no longer this player's to enter goes away.
        session.Send(WeddingPacket.InvitationClear());
        // The client shows a ticket again when it gets it again, so a field entry sends them all anew.
        lock (ticketsSent) {
            ticketsSent.Clear();
        }
        SendTickets();
        if (!ticketCheckScheduled) {
            ticketCheckScheduled = true;
            session.Scheduler.ScheduleRepeated(SendTickets, TimeSpan.FromSeconds(TicketCheckSeconds), skipFirst: true);
        }
    }

    // The client offers the way in only at the moment a ticket arrives (WeddingManager::OnInvitationTicket
    // marks the list, RefreshTickets then drops a ticket whose time is more than 1800 s away), so a ticket
    // sent before the window opens shows nothing. The session's own event queue looks once a minute for a
    // window that opened since, and sends each ticket once.
    private const int TicketCheckSeconds = 60;
    private readonly HashSet<(long MarriageId, long CeremonyTime)> ticketsSent = [];
    private bool ticketCheckScheduled;

    private void SendTicket(long marriageId, WeddingHall hall) {
        lock (ticketsSent) {
            if (!WeddingInviteRules.NewTicket(ticketsSent, marriageId, hall.CeremonyTime)) {
                return;
            }
        }
        session.Send(WeddingPacket.Ticket(marriageId, hall));
    }

    // Wedding 25: the hall was held, so a ticket this session sent for it is taken back. The ceremony sends it
    // at the vow to the ticket holders in the hall; anyone else holding the ticket gets it on the next check.
    public void TakeBackTicket(long marriageId) {
        lock (ticketsSent) {
            if (!WeddingInviteRules.TakeBackTicket(ticketsSent, marriageId)) {
                return;
            }
        }
        session.Send(WeddingPacket.InvitationRemove(marriageId));
    }

    // The ticket is the client's way into the hall (Wedding 0x1a). The couple gets its own while the
    // ceremony time is inside the client's window.
    private void SendTickets() {
        if (WeddingHall.Id != 0 && Marriage.Id != 0
            && WeddingInviteRules.CoupleTicket(Marriage.Status, WeddingHall.CeremonyTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), WeddingCeremony.EnterWindowSeconds)) {
            SendTicket(Marriage.Id, WeddingHall);
        }
        SendGuestTickets();
    }

    // An invited guest gets the hall's ticket the same way, under the marriage id that Wedding 0x1a sends back.
    private void SendGuestTickets() {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        List<(WeddingHall Hall, MaritalStatus CoupleStatus)> halls;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            halls = db.GetGuestWeddingHalls(session.CharacterId, now - WeddingCeremony.EnterWindowSeconds, now + WeddingCeremony.EnterWindowSeconds);
        }
        var activeGuestMarriages = new HashSet<long>();
        foreach ((WeddingHall hall, MaritalStatus coupleStatus) in halls) {
            if (WeddingInviteRules.GuestTicket(hall.GuestList, session.CharacterId, hall.MarriageId, Marriage.Id, coupleStatus, hall.CeremonyTime, now, WeddingCeremony.EnterWindowSeconds)) {
                activeGuestMarriages.Add(hall.MarriageId);
                SendTicket(hall.MarriageId, hall);
            } else if (!WeddingInviteRules.HallNotHeld(coupleStatus)) {
                TakeBackTicket(hall.MarriageId);
            }
        }

        // A hall whose reservation ended (cancelled, expired or broken) is no longer listed: a ticket sent for it
        // goes too, unless it is this player's own hall.
        long ownActive = WeddingHall.Id != 0 && Marriage.Id != 0 && WeddingInviteRules.HallNotHeld(Marriage.Status) ? Marriage.Id : 0;
        List<long> stale;
        lock (ticketsSent) {
            stale = ticketsSent.Select(ticket => ticket.MarriageId).Distinct()
                .Where(id => id != ownActive && !activeGuestMarriages.Contains(id)).ToList();
        }
        foreach (long marriageId in stale) {
            TakeBackTicket(marriageId);
        }
    }

    // Wedding 0x1c: the guests are stored on the hall, the meso for them is taken, each gets the invitation
    // mail (mail type 112, whose wedding text the client's mail list reads, WeddingManager::ReadTicketMail) and
    // the sender gets Wedding 0x1d and the new invited list. Either of the couple may send.
    public WeddingError SendInvitations(IReadOnlyCollection<long> guests) {
        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using GameStorage.Request db = session.GameStorage.Context();
        if (WeddingHall.Id != 0) {
            // The partner may have sent invitations since this session loaded the hall.
            WeddingHall? stored = db.GetWeddingHall(Marriage);
            if (stored != null) {
                WeddingHall.GuestList = stored.GuestList;
            }
        }

        Dictionary<long, long> accounts = guests.Count == 0 ? new Dictionary<long, long>() : db.GetCharacterAccounts(guests.ToList());
        (bool send, WeddingError error, long cost) = WeddingInviteRules.Check(WeddingHall.Id, WeddingHall.CeremonyTime, now, WeddingHall.GuestList,
            guests, accounts.Count, constants.WeddingInvitationMaxCount, session.Currency.Meso, constants.WeddingInvitationMeso);
        if (!send) {
            return error;
        }
        // The price is taken here, without a packet, so that no take on another thread can come between the
        // check and the stored guests; it goes back when the store refuses or throws.
        if (!session.Currency.TryTakeMeso(cost, notify: false)) {
            return WeddingError.s_wedding_result_lack_meso_invitation;
        }

        // The stored list is tested again under the row lock; nothing is paid or mailed when it refuses.
        Dictionary<long, long>? list;
        WeddingError addError;
        try {
            list = db.AddWeddingGuests(WeddingHall.Id, accounts, constants.WeddingInvitationMaxCount, out addError);
        } catch {
            session.Currency.ReturnMeso(cost, notify: false);
            throw;
        }
        if (list == null) {
            session.Currency.ReturnMeso(cost, notify: false);
            return addError != WeddingError.none ? addError : WeddingError.s_wedding_result_not_find_weddinghall;
        }
        WeddingHall.GuestList = list;
        session.Currency.NotifyMeso();
        // The guests are stored: a crash before the next session save would give the invitations for nothing.
        session.SavePurchase();

        MailGuests(db, WeddingHall, guests, WeddingGuestMail.Invite);

        session.Send(WeddingPacket.InvitationOk());
        session.Send(WeddingPacket.UpdateHall(WeddingHall));
        long partnerId = Partner.CharacterId;
        if (partnerId != 0 && session.FindSession(partnerId, out GameSession? partnerSession) && partnerSession.Marriage.WeddingHall.Id == WeddingHall.Id) {
            partnerSession.Marriage.WeddingHall.GuestList = new Dictionary<long, long>(list);
            partnerSession.Send(WeddingPacket.UpdateHall(partnerSession.Marriage.WeddingHall));
        }
        return WeddingError.none;
    }

    // A mail of type 112 to each guest, from this player. The mail list shows the title and text the server
    // sends (UIMailListDialog::SetMailInfo) and reads a text given as a string key from the client's own table
    // (MailTextValue::Load); the table has a pair of keys for the invitation, the change and the cancel.
    private void MailGuests(GameStorage.Request db, WeddingHall hall, IEnumerable<long> guests, WeddingGuestMail kind) {
        string senderName = session.Player.Value.Character.Name;
        (StringCode title, StringCode content) = WeddingInviteRules.MailKeys(kind);
        foreach (long guestId in guests) {
            var mail = new Mail {
                ReceiverId = guestId,
                SenderId = session.CharacterId,
                SenderName = senderName,
                Type = MailType.WeddingInvite,
            };
            mail.SetTitle(title);
            mail.SetContent(content);
            mail.SetWeddingInvite(hall, cancel: kind == WeddingGuestMail.Cancel);
            mail = db.CreateMail(mail);
            if (mail == null) {
                logger.Error("Failed to create the wedding guest mail for {CharacterId}", guestId);
                continue;
            }

            try {
                session.World.NotifyMail(guestId, mail.Id);
            } catch { /* ignored */ }
        }
    }

    // The vow was completed in the hall (trigger WeddingVowComplete) and the marriage is stored as married.
    public void SetMarried(long marriageTime) {
        if (Marriage.Id == 0) {
            return;
        }

        // Read again: the vow stored the wedding's line of the exp log with the state.
        ReadAgain();
        Marriage.Status = MaritalStatus.Married;
        Marriage.MarriageTime = marriageTime;
        MarriageInfo info = session.Player.Value.Character.MarriageInfo;
        info.Status = MaritalStatus.Married;
        info.MarriageTime = marriageTime;
        session.Send(WeddingPacket.UpdateMarriage(Marriage));
        TakeBackTicket(Marriage.Id);
    }

    private void CheckEngagementExpiration() {
        if (Marriage.CreationTime <= 0 || Marriage.Status != MaritalStatus.Engaged ||
            Marriage.CreationTime.FromEpochSeconds().AddDays(7) >= DateTime.Now) {
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        if (!db.DeleteMarriage(Marriage.Id)) {
            session.Send(WeddingPacket.Error(WeddingError.s_wedding_result_err_system));
            return;
        }

        var mail = new Mail {
            ReceiverId = Marriage.Partner2.CharacterId,
            SenderId = Marriage.Partner2.CharacterId,
            Type = MailType.System,
            Content = 40000006.ToString(),
        };

        mail = db.CreateMail(mail);
        if (mail == null) {
            logger.Error("Failed to create mail for expired engagement for {CharacterId}", Marriage.Partner2.CharacterId);
        } else {
            try {
                session.World.NotifyMail(Marriage.Partner2.CharacterId, mail.Id);
            } catch { /* ignored */
            }
        }

        var partnerMail = new Mail {
            ReceiverId = Marriage.Partner1.CharacterId,
            SenderId = Marriage.Partner1.CharacterId,
            Type = MailType.System,
            Content = 40000006.ToString(),
        };

        partnerMail = db.CreateMail(partnerMail);
        if (partnerMail == null) {
            logger.Error("Failed to create mail for expired engagement for {CharacterId}", Marriage.Partner1.CharacterId);
        } else {
            try {
                session.World.NotifyMail(Marriage.Partner1.CharacterId, partnerMail.Id);
            } catch { /* ignored */
            }
        }


        try {
            session.World.Marriage(new MarriageRequest {
                ReceiverId = Marriage.Partner1.CharacterId,
                RemoveMarriage = new MarriageRequest.Types.RemoveMarriage(),
            });
        } catch { /* ignored */
        }

        RemoveMarriage(false);
    }

    // WeddingManager::IsInProgress (weddingmanager.cpp:1174): married, also during a divorce.
    public static bool InProgress(MaritalStatus status) {
        return status is MaritalStatus.Married or MaritalStatus.DivorceFiledByGroom or MaritalStatus.DivorceFiledByBride;
    }

    // The wedding recall works while the wedding is in progress.
    public static bool CanRecall(MaritalStatus status) => InProgress(status);

    // Fallback when ConstantsTable.RecallPortalKeepTime is missing or 0 (Server.m2d sets 60s).
    public const int DefaultRecallKeepSeconds = 60;

    public static long RecallKeepSeconds(int configured) => configured > 0 ? configured : DefaultRecallKeepSeconds;

    /// <summary>
    /// The wedding recall scroll (RecallWedding): offers the recall to the partner, who must be online
    /// (WeddingManager::ApplyPartner). False when the field forbids recalls or the partner cannot get it.
    /// </summary>
    public bool Recall() {
        if (session.Field == null || !session.Field.Metadata.CashCall.Recall || !CanRecall(Marriage.Status)) {
            return false;
        }
        long partnerId = Partner.CharacterId;
        if (partnerId == 0 || !session.PlayerInfo.GetOrFetch(partnerId, out PlayerInfo? partnerInfo) || !partnerInfo.Online) {
            return false;
        }

        long keepSeconds = RecallKeepSeconds(session.ServerTableMetadata.ConstantsTable.RecallPortalKeepTime);
        try {
            MarriageResponse response = session.World.Marriage(new MarriageRequest {
                ReceiverId = partnerId,
                Recall = new MarriageRequest.Types.Recall {
                    CallerId = session.CharacterId,
                    Name = session.PlayerName,
                    MapId = session.Field.MapId,
                    EndTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + keepSeconds,
                },
            });
            return response.Error == 0;
        } catch (Grpc.Core.RpcException ex) {
            logger.Error(ex, "Wedding recall by {CharacterId} failed", session.CharacterId);
            return false;
        }
    }

    // The reserved hall ends WeddingCeremony.HallKeepSeconds after the ceremony time. Only the hall goes: the
    // couple stays what it is, engaged when the vow was not reached and married when it was.
    public void CheckMarriageHallExpiration() {
        if (!WeddingCeremony.HallExpired(WeddingHall.Id, WeddingHall.CeremonyTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds())) {
            return;
        }

        using GameStorage.Request db = session.GameStorage.Context();
        if (!db.DeleteWeddingHall(WeddingHall.Id)) {
            logger.Error("Failed to delete wedding hall for {CharacterId}. Hall Id: {WeddingHallId}", session.CharacterId, WeddingHall.Id);
            return;
        }

        try {
            session.World.Marriage(new MarriageRequest {
                ReceiverId = Partner.CharacterId,
                RemoveWeddingHall = new MarriageRequest.Types.RemoveWeddingHall(),
            });
        } catch { /* ignored */ }

        (Marriage, WeddingHall) = WeddingCeremony.AfterHallExpiry(Marriage);
    }

    #region Divorce
    private const int MailFiled = 40000001; // to the filer: the partner's name, the end of the cooling off
    private const int MailFiledOn = 40000002; // to the other: the filer's name, the end of the cooling off
    private const int MailAgreedFiler = 40000003; // to the filer: the other agreed, the fee comes back
    private const int MailAgreed = 40000004; // to the one who agreed
    private const int MailCoolingOffEnd = 40000005; // to both: the cooling off ended, divorced
    private const int MailCancelled = 40000007; // to both: the filer's name
    private const int MailMutual = 40000011; // to both

    // A mutual divorce the partner asked for and this player has not answered: the partner's character id.
    // Taken under ProposalLock; dropped when this player leaves the field and after DivorceRules.AskTimeoutMs.
    private long divorceAskFrom;
    private long divorceAskExpireTick;

    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    // The passive wedding skill effects given by RefreshSkillBuffs: effect id -> level.
    private readonly Dictionary<int, short> skillEffects = new();

    // This player filed the divorce that is in its cooling off.
    private bool IsFiler => DivorceRules.FilerId(Marriage.Status, Marriage.Partner1.CharacterId, Marriage.Partner2.CharacterId) == session.CharacterId;

    // Reads the stored marriage again and shows it. Used after every change of its state, on both partners.
    // Each partner reads the marriage again after a divorce is completed (here, or through the world server on
    // another channel), so the one who reads it divorced counts the divorce. A partner offline at that time is
    // not counted: the marriage is read divorced at login, with nothing to tell it from an older divorce.
    public void Reload() {
        bool divorced = Read();
        session.Send(WeddingPacket.UpdateMarriage(Marriage));
        if (divorced) {
            session.ConditionUpdate(ConditionType.wedding_divorce);
        }
        // A wedding recall can no longer be answered once the couple cannot recall (divorced).
        if (!CanRecall(Marriage.Status)) {
            session.CloseRecall(RecallScrollType.Wedding);
        }
        ScheduleSkillBuffs();
    }

    // The marriage and its hall again, for a session that is not in its field yet (GameSession.RereadWorldState): Load
    // shows them at the field entry.
    public void Reread() {
        bool divorced = Read();
        using (GameStorage.Request db = session.GameStorage.Context()) {
            WeddingHall = db.GetWeddingHall(Marriage) ?? WeddingHall.Default;
        }
        if (divorced) {
            session.ConditionUpdate(ConditionType.wedding_divorce);
        }
    }

    // True when the marriage was completed as a divorce since it was read last.
    private bool Read() {
        long beforeId = Marriage.Id;
        MaritalStatus before = Marriage.Status;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            Marriage = db.GetMarriage(session.CharacterId) ?? Marriage.Default;
            session.Player.Value.Character.MarriageInfo = db.GetMarriageInfo(session.CharacterId);
        }
        Marriage.Exp = GetExp();
        return DivorceRules.JustDivorced(beforeId, before, Marriage.Id, Marriage.Status);
    }

    // RefreshSkillBuffs on the field's thread, which owns the player's buffs: Reload and RemoveMarriage also run
    // from the world server's calls (ChannelService) and from packet handlers.
    private void ScheduleSkillBuffs() {
        if (session.Field is not { } field) {
            return;
        }
        field.Scheduler.Schedule(() => {
            if (session.Field == field) {
                RefreshSkillBuffs();
            }
        });
    }

    // The passive wedding skills' effects of the marriage's grade (WeddingSkillRules.PassiveEffects): a missing one is
    // given, one at another level is replaced, and one the marriage no longer reaches (a divorce, a lower grade) is
    // taken. Called at every field entry and whenever the marriage is read again. The effects have no duration
    // (keepCondition 99) and are kept through death.
    public void RefreshSkillBuffs() {
        if (session.Field is not { } field || session.Player is not { } player) {
            return;
        }
        if (!MarriageExpRules.CountsWeddingExp(Marriage.Status) && skillEffects.Count == 0) {
            return;
        }
        List<(int Id, short Level)> effects = WeddingSkillRules.PassiveEffects(Marriage.Status, GradeExp(),
            session.TableMetadata.WeddingTable, (id, level) => field.SkillMetadata.TryGetEffect(id, level, out _));
        lock (skillEffects) {
            foreach ((int id, short level) in skillEffects.ToArray()) {
                if (!effects.Contains((id, level))) {
                    player.Buffs.Remove(id, player.ObjectId);
                    skillEffects.Remove(id);
                }
            }
            foreach ((int id, short level) in effects) {
                if (player.Buffs.HasBuff(id, level)) {
                    skillEffects[id] = level;
                    continue;
                }
                if (player.Buffs.AddBuff(player, player, id, level, field.FieldTick)) {
                    skillEffects[id] = level;
                }
            }
        }
    }

    // The partner reads the marriage again: directly on this channel, through the world server on another.
    // An offline partner reads it at the next login.
    private void ReloadPartner(long partnerId) {
        if (partnerId == 0) {
            return;
        }
        if (session.FindSession(partnerId, out GameSession? partnerSession)) {
            partnerSession.Marriage.Reload();
            return;
        }

        try {
            session.World.Marriage(new MarriageRequest {
                ReceiverId = partnerId,
                Reload = new MarriageRequest.Types.Reload(),
            });
        } catch { /* ignored */ }
    }

    private void SendDivorceMail(GameStorage.Request db, long receiverId, int mailId, long meso = 0, params string[] args) {
        NotifyDivorceMail(CreateDivorceMail(db, receiverId, mailId, meso, args));
    }

    // Null when the mail was not stored.
    private Mail? CreateDivorceMail(GameStorage.Request db, long receiverId, int mailId, long meso = 0, params string[] args) {
        Mail? mail = db.CreateMail(new Mail {
            ReceiverId = receiverId,
            SenderId = receiverId,
            Type = MailType.System,
            Content = mailId.ToString(),
            ContentArgs = args.Select(arg => ("str", arg)).ToList(),
            Meso = meso,
        });
        if (mail == null) {
            logger.Error("Failed to create divorce mail {MailId} for {CharacterId}", mailId, receiverId);
        }
        return mail;
    }

    private void NotifyDivorceMail(Mail? mail) {
        if (mail != null) {
            session.World.NotifyMail(mail.ReceiverId, mail.Id);
        }
    }

    // The filed divorce |marriageId| ends as the partner of the filer agrees. The filer paid the fee when filing and
    // gets it back with a mail: the end and that mail are stored in one transaction, so no divorce ends with the fee
    // lost. The end is one update that tests the stored state, so a second agreement refunds nothing.
    private bool CompleteAgreedDivorce(long marriageId, long filerId, long fee, long now) {
        Mail? refund = null;
        bool refused = false;
        if (!session.TrySavePurchase(db => {
                refused = !db.CompleteDivorce(marriageId, filed: true, now.FromEpochSeconds());
                return !refused && (refund = CreateDivorceMail(db, filerId, MailAgreedFiler, fee)) != null;
            }, () => refused, out _)) {
            return false;
        }
        NotifyDivorceMail(refund);
        return true;
    }

    private static string MailDate(long time) {
        return DateTimeOffset.FromUnixTimeSeconds(time).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    }

    // The two ends that need no request: a filed divorce is complete when its cooling off ends, and a divorced
    // marriage is gone when the propose cooltime ends. Checked when the marriage is loaded and before anything
    // that depends on its state.
    public void CheckDivorceExpiration() {
        if (Marriage.Id == 0) {
            return;
        }

        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        long now = Now;
        long marriageId = Marriage.Id;
        long partnerId = Partner.CharacterId;
        if (DivorceRules.CoolingOffOver(Marriage.Status, Marriage.DivorceTime, constants.WeddingCoolingOffDay, now)) {
            // Divorced at the end of the cooling off, whenever that is noticed.
            long end = DivorceRules.CoolingOffEnd(Marriage.DivorceTime, constants.WeddingCoolingOffDay);
            using (GameStorage.Request db = session.GameStorage.Context()) {
                if (db.CompleteDivorce(marriageId, filed: true, end.FromEpochSeconds())) {
                    SendDivorceMail(db, session.CharacterId, MailCoolingOffEnd);
                    SendDivorceMail(db, partnerId, MailCoolingOffEnd);
                }
            }
            Reload();
            ReloadPartner(partnerId);
        }

        if (Marriage.Id == marriageId && DivorceRules.ProposeCooltimeOver(Marriage.Status, Marriage.DivorceTime, constants.WeddingProposeCooltime, now)) {
            using (GameStorage.Request db = session.GameStorage.Context()) {
                db.DeleteDivorced(marriageId);
            }
            Reload();
            ReloadPartner(partnerId);
        }
    }

    // weddingState, marriageDate and coolingOff of an npc script condition.
    public bool ScriptCondition(MaritalStatus? userState, int marriageDays, string? coolingOff) {
        CheckDivorceExpiration();
        return DivorceRules.ScriptCondition(userState, marriageDays, coolingOff, Marriage.Status, IsFiler, Marriage.MarriageTime, Now);
    }

    // weddingHallBooking: whether the marriage has a reserved hall. A hall past its keep time is dropped first.
    public bool HasReservation(bool? wanted) {
        CheckMarriageHallExpiration();
        return WeddingInviteRules.HasReservation(wanted, WeddingHall.Id);
    }

    // A divorce step of an npc script function. False when it is refused; the client was then sent the reason.
    public bool DivorceFunction(string function) {
        if (session.Field == null) {
            return false;
        }

        ConstantsTable constants = session.ServerTableMetadata.ConstantsTable;
        long now = Now;
        long fee = constants.WeddingDivorceMeso;
        WeddingError error;
        switch (function) {
            case DivorceRules.FunctionFile:
                error = DivorceRules.CheckFile(Marriage.Status, Marriage.MarriageTime, constants.WeddingDivorceRequireMarriageDay, session.Currency.Meso, fee, now);
                break;
            case DivorceRules.FunctionAgree:
                error = DivorceRules.CheckAgree(Marriage.Status, IsFiler, Marriage.DivorceTime, constants.WeddingCoolingOffDay, now);
                break;
            case DivorceRules.FunctionCancel:
                error = DivorceRules.CheckCancel(Marriage.Status, IsFiler, Marriage.DivorceTime, constants.WeddingCoolingOffDay, now);
                break;
            case DivorceRules.FunctionMutual:
                error = DivorceRules.CheckMutual(Marriage.Status);
                break;
            default:
                logger.Warning("Unknown divorce function {Function} for {CharacterId}", function, session.CharacterId);
                return false;
        }

        if (error != WeddingError.none) {
            session.Send(WeddingPacket.Error(error));
            CheckDivorceExpiration();
            return false;
        }

        long marriageId = Marriage.Id;
        long partnerId = Partner.CharacterId;
        string partnerName = Partner.Name;
        if (function == DivorceRules.FunctionMutual) {
            // The partner is asked (Wedding 8) and answers with Wedding 9. Both stand at the npc.
            if (!session.Field.TryGetPlayerById(partnerId, out FieldPlayer? partner)) {
                session.Send(WeddingPacket.Error(WeddingError.s_wedding_result_err_same_field));
                return false;
            }

            lock (ProposalLock) {
                MarriageManager other = partner.Session.Marriage;
                long tick = Environment.TickCount64;
                // One ask at a time, in either direction: the box is not opened again while one waits.
                if (DivorceRules.AskOpen(other.divorceAskFrom, other.divorceAskExpireTick, tick)
                    || DivorceRules.AskOpen(divorceAskFrom, divorceAskExpireTick, tick)) {
                    return false;
                }
                other.divorceAskFrom = session.CharacterId;
                other.divorceAskExpireTick = tick + DivorceRules.AskTimeoutMs;
            }
            partner.Session.Send(WeddingPacket.DivorceRequest());
            return true;
        }

        // The filing fee was checked above against the balance; it is taken in one step here, and a take on
        // another thread in between answers as the check would have.
        if (function == DivorceRules.FunctionFile && !session.Currency.TryTakeMeso(fee)) {
            session.Send(WeddingPacket.Error(WeddingError.s_wedding_result_lack_meso_divorce));
            return false;
        }

        bool stored;
        using (GameStorage.Request db = session.GameStorage.Context()) {
            switch (function) {
                case DivorceRules.FunctionFile:
                    // The fee is taken first (above) and saved in the transaction of the filing, so that no filed
                    // divorce is stored without its fee paid; a filing that is not stored gives it back (in one step,
                    // as the take above: a gain on the field's thread meanwhile is kept). A purchase save: before, the
                    // filing had a transaction of its own without the account lock, and one whose end was unknown gave
                    // the fee back for a filing that may be stored.
                    bool refused = false;
                    stored = session.TrySavePurchase(purchase => {
                        refused = !purchase.FileDivorce(marriageId, session.CharacterId, now.FromEpochSeconds());
                        return !refused;
                    }, () => refused, () => session.Currency.ChangeMeso(DivorceRules.MesoAfterFiling(0, fee, stored: false)), out _);
                    if (stored) {
                        string end = MailDate(DivorceRules.CoolingOffEnd(now, constants.WeddingCoolingOffDay));
                        SendDivorceMail(db, session.CharacterId, MailFiled, 0, partnerName, end);
                        SendDivorceMail(db, partnerId, MailFiledOn, 0, session.PlayerName, end);
                    }
                    break;
                case DivorceRules.FunctionAgree:
                    stored = CompleteAgreedDivorce(marriageId, partnerId, fee, now);
                    if (stored) {
                        SendDivorceMail(db, session.CharacterId, MailAgreed);
                    }
                    break;
                default:
                    stored = db.CancelDivorce(marriageId, session.CharacterId);
                    if (stored) {
                        SendDivorceMail(db, session.CharacterId, MailCancelled, 0, session.PlayerName);
                        SendDivorceMail(db, partnerId, MailCancelled, 0, session.PlayerName);
                    }
                    break;
            }
        }

        if (!stored) {
            // The stored marriage is not what this session held (the partner changed it on another channel).
            session.Send(WeddingPacket.Error(WeddingError.s_wedding_result_invaild_state_divorce));
        }
        Reload();
        ReloadPartner(partnerId);
        return stored;
    }

    // Wedding 9: the answer to the partner's ask for a mutual divorce.
    public void DivorceAnswer(short answer) {
        long askerId;
        long expireTick;
        lock (ProposalLock) {
            askerId = divorceAskFrom;
            expireTick = divorceAskExpireTick;
            divorceAskFrom = 0;
        }

        bool askerInField = askerId != 0 && session.Field != null && session.Field.TryGetPlayerById(askerId, out _);
        if (!DivorceRules.CanAnswerAsk(askerId, expireTick, Environment.TickCount64, Partner.CharacterId, askerInField)) {
            // Nothing is asked (any more): the client's text for a marriage that is in no state to divorce.
            session.Send(WeddingPacket.Error(WeddingError.s_wedding_result_invaild_state_divorce));
            return;
        }
        if (answer != DivorceRules.AnswerYes) {
            return;
        }

        WeddingError error = DivorceRules.CheckMutual(Marriage.Status);
        if (error == WeddingError.none) {
            using GameStorage.Request db = session.GameStorage.Context();
            if (db.CompleteDivorce(Marriage.Id, filed: false, Now.FromEpochSeconds())) {
                SendDivorceMail(db, session.CharacterId, MailMutual);
                SendDivorceMail(db, askerId, MailMutual);
            } else {
                error = WeddingError.s_wedding_result_only_marriage_user;
            }
        }

        if (error != WeddingError.none) {
            session.Send(WeddingPacket.Error(error));
        }
        Reload();
        ReloadPartner(askerId);
    }

    // Wedding 7: the partner who did not file goes to the divorce field, where the npc of the agree step is.
    public void DivorceVisit() {
        CheckDivorceExpiration();
        WeddingError error = DivorceRules.CheckVisit(Marriage.Status, IsFiler);
        if (error != WeddingError.none) {
            session.Send(WeddingPacket.Error(error));
            return;
        }
        if (!DivorceRules.CanVisitFrom(session.Field != null, session.Player.IsDead, session.Field is Field.DungeonFieldManager, session.Field?.Wedding != null)) {
            session.RefuseFieldEnter("the divorce field is not entered from here (dead, in a dungeon or at a wedding)");
            return;
        }

        session.ChangeField(session.ServerTableMetadata.ConstantsTable.WeddingDivorceFieldID);
    }
    #endregion

    public void RemoveMarriage(bool update = true) {
        session.Marriage.Marriage = Marriage.Default;
        session.Player.Value.Character.MarriageInfo = new MarriageInfo();
        if (update) {
            session.Send(WeddingPacket.UpdateMarriage(Marriage));
        }
        ScheduleSkillBuffs();
    }

    public void RemoveWeddingHall(bool update = true) {
        session.Marriage.WeddingHall = WeddingHall.Default;
        // The hall was cancelled by the partner while not in the same field: this side's 0x0D ask ends too.
        ClearReservationAsk();
        if (update) {
            session.Send(WeddingPacket.UpdateHall(WeddingHall));
        }
        // The hall is gone, so is the way in: the couple's own ticket for it (Wedding 25).
        if (Marriage.Id != 0) {
            TakeBackTicket(Marriage.Id);
        }
    }

    // The exp sent to the client (Wedding 0's exp long): the log's sum only. The client adds the marriedLife row's exp
    // for each day since the vow itself (WeddingProxy::GetExp, weddingproxy.cpp:705); the days were sent in it too,
    // counted from the engagement, so the client counted them twice.
    private long GetExp() {
        return Marriage.ExpHistory.Sum(exp => exp.Amount);
    }

    // The exp the marriage's grade is read from, as the client counts it (MarriageExpRules.GradeExp): the passive
    // wedding skills and the skill item (Wedding 37) use it.
    public long GradeExp() {
        int marriedLife = session.TableMetadata.WeddingTable.Rewards.TryGetValue(MarriageExpType.marriedLife, out WeddingReward? reward)
            ? reward.Amount : 0;
        return MarriageExpRules.GradeExp(Marriage.Status, Marriage.MarriageTime.FromEpochSeconds(), DateTime.Now, marriedLife, GetExp());
    }

    public WeddingError Propose(FieldPlayer target) {
        if (!WeddingProposeRules.GenderPairAllowed(session.Player.Value.Character.Gender, target.Value.Character.Gender,
                session.ServerTableMetadata.FeatureTable.IsOn(WeddingProposeRules.BlockSexFeature))) {
            return WeddingError.s_wedding_result_err_wedding_block_gender;
        }
        // Client checks constants.xml WeddingProposeItemID (GetWeddingProposeItemId, weddingproxy.cpp:678;
        // WeddingManager::CheckPropose, weddingmanager.cpp:1047; KMS 20001697, built-in default 11600482).
        int proposeItemId = session.ServerTableMetadata.ConstantsTable.WeddingProposeItemID;
        if (!session.Item.Inventory.Find(proposeItemId).Any()) {
            return WeddingError.s_wedding_result_err_not_find_propose_item;
        }

        // Neither side may be engaged, married, in a divorce or in the propose cooltime after one.
        CheckDivorceExpiration();
        WeddingError stateError = DivorceRules.ProposeFrom(Marriage.Status);
        if (stateError != WeddingError.none) {
            return stateError;
        }

        target.Session.Marriage.CheckDivorceExpiration();
        stateError = DivorceRules.ProposeTo(target.Session.Marriage.Marriage.Status);
        if (stateError != WeddingError.none) {
            return stateError;
        }

        if (!session.Buddy.IsBuddy(target.Value.Character.Id)) {
            return WeddingError.s_wedding_result_err_not_buddy;
        }

        // Only the proposer holds the ring (WeddingManager::CheckPropose; the answer box checks no item).
        return WeddingError.s_wedding_msg_box_propose_to;
    }

    // This player accepts the proposal of target. The proposal uses up one ring of the proposer, the only one the
    // client asks for (WeddingManager::CheckPropose, weddingmanager.cpp:1047); the one who accepts needs none.
    // The marriage row and the ring's bag row are stored in one transaction (a purchase save of the proposer, under
    // the proposer's account lock), the ring taken from the bag at its commit: a save that fails leaves the ring with
    // the proposer and stores no marriage. Before, the ring was taken only in memory after the marriage was
    // committed, so a crash before the proposer's next session save kept both the marriage and the ring.
    public WeddingError AcceptProposal(FieldPlayer target) {
        int proposeItemId = target.Session.ServerTableMetadata.ConstantsTable.WeddingProposeItemID;
        if (!target.Session.Item.Inventory.Find(proposeItemId).Any()) {
            return WeddingError.s_wedding_result_err_not_find_propose_item;
        }

        Marriage? marriage = null;
        bool ringTaken = true;
        bool noRing = false;
        bool stored = target.Session.TrySavePurchase(db => {
            if (!target.Session.Item.Inventory.Find(proposeItemId).Any()) {
                noRing = true;
                return false;
            }
            marriage = db.AddMarriage(session.CharacterId, target.Session.CharacterId);
            if (marriage == null) {
                return false;
            }
            // The ring is looked up after the row is written: the stack found before may have moved or merged since.
            Item? ring = target.Session.Item.Inventory.Find(proposeItemId).FirstOrDefault();
            if (ring == null || !target.Session.Item.Inventory.SaveConsumed(db, ring.Uid, 1)) {
                noRing = true;
                marriage = null;
                return false;
            }
            long ringUid = ring.Uid;
            db.AfterCommit(() => ringTaken = target.Session.Item.Inventory.ConsumeStored(ringUid, 1));
            return true;
        });
        if (!stored || marriage == null) {
            return noRing ? WeddingError.s_wedding_result_err_not_find_propose_item : WeddingError.s_wedding_result_err_system;
        }
        if (!ringTaken) {
            logger.Error("Proposal ring of {CharacterId}: stored as used but not taken from the bag", target.Session.CharacterId);
        }
        Marriage = marriage;
        session.Send(WeddingPacket.Engaged(Marriage));

        using GameStorage.Request db = session.GameStorage.Context();
        Marriage? targetMarriage = db.GetMarriage(target.Session.CharacterId);
        if (targetMarriage == null) {
            return WeddingError.s_wedding_result_err_system;
        }

        target.Session.Marriage.Marriage = targetMarriage;
        target.Session.Send(WeddingPacket.Engaged(targetMarriage));
        return WeddingError.none;
    }

    public bool ValidHallTime(long ceremonyTime, out WeddingError error) {
        error = WeddingReservationRules.CheckTime(ceremonyTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (error != WeddingError.none) {
            return false;
        }
        using GameStorage.Request db = session.GameStorage.Context();
        if (!db.WeddingHallTimeIsAvailable(ceremonyTime)) {
            error = WeddingError.s_wedding_result_already_same_reservation;
            return false;
        }
        return true;
    }

    public WeddingError ReserveHall(WeddingHall hall, bool useCoupon = false) {
        if (session.Field is null) return WeddingError.s_wedding_result_err_system;
        WeddingError rule = WeddingReservationRules.CheckReserve(Marriage.Status, Marriage.CreationTime, HeldTime, hall.CeremonyTime,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), session.ServerTableMetadata.ConstantsTable.WeddingPromiseLimitDay,
            session.ServerTableMetadata.ConstantsTable.WeddingHallModifyLimitHour);
        if (rule != WeddingError.none) {
            return rule;
        }
        if (!ValidHallTime(hall.CeremonyTime, out WeddingError error)) {
            return error;
        }

        if (!session.TableMetadata.WeddingTable.Packages.TryGetValue(hall.PackageId, out WeddingPackage? package) ||
            !package.Halls.TryGetValue(hall.PackageHallId, out WeddingPackage.HallData? hallData)) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }

        long couponUid = 0;
        if (useCoupon) {
            Item? coupon = session.Item.Inventory.Find(WeddingHallPayRules.CouponTag(package.Id)).FirstOrDefault();
            if (coupon == null) {
                return WeddingError.s_wedding_result_lack_coupon;
            }

            couponUid = coupon.Uid;
        } else {
            if (session.Currency.CanAddMeret(-hallData.MeretCost) != -hallData.MeretCost) {
                return WeddingError.s_wedding_result_err_lack_meratal;
            }
        }

        if (!session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? partner)) {
            return WeddingError.s_wedding_result_err_same_field;
        }

        // Only the partner is asked, and only that partner confirms (it used to be set on both, so the one who
        // reserved could confirm their own reservation and take the partner's merets). The partner is found by id,
        // not by a name that can change.
        partner.Session.Marriage.UnconfirmedReservation = hall;
        partner.Session.Marriage.reservationAskedBy = session.CharacterId;
        partner.Session.Marriage.reservationCouponUid = couponUid;

        partner.Session.Send(WeddingPacket.Reserve(hall));
        return WeddingError.s_wedding_result_send_wedding_hall_reservation;
    }

    // The asked partner said no: the ask is gone.
    public void DeclineReservation() {
        if (reservationAskedBy == 0) {
            return;
        }
        ClearReservationAsk();
    }

    private void ClearReservationAsk() {
        reservationAskedBy = 0;
        reservationCouponUid = 0;
        UnconfirmedReservation = null;
    }

    // The client's CheckReservationCancel (weddingproxy.cpp:574), the test of a cancel and of a change, on the hall
    // this marriage holds, for the partner who asks.
    private WeddingError CheckEdit(long characterId) {
        return WeddingReservationRules.CheckEdit(Marriage.Status, Marriage.CreationTime, WeddingHall.ReserverCharacterId, characterId,
            WeddingHall.CeremonyTime, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), session.ServerTableMetadata.ConstantsTable.WeddingPromiseLimitDay,
            session.ServerTableMetadata.ConstantsTable.WeddingHallModifyLimitHour);
    }

    // The ceremony time of the hall this marriage holds, 0 for none.
    private long HeldTime => WeddingHall is { Id: not 0 } held ? held.CeremonyTime : 0;

    public WeddingError ConfirmReservation() {
        if (session.Field is null) return WeddingError.s_wedding_result_err_system;
        if (UnconfirmedReservation == null || reservationAskedBy == 0 || reservationAskedBy != Partner.CharacterId) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }
        // The reservation's tests are run again at the yes: the promise limit, the time limit or the hall's time may
        // have passed, or the time been taken, while the box was open. A refused ask is gone.
        WeddingError rule = WeddingReservationRules.CheckReserve(Marriage.Status, Marriage.CreationTime, HeldTime, UnconfirmedReservation.CeremonyTime,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), session.ServerTableMetadata.ConstantsTable.WeddingPromiseLimitDay,
            session.ServerTableMetadata.ConstantsTable.WeddingHallModifyLimitHour);
        if (rule == WeddingError.none) {
            ValidHallTime(UnconfirmedReservation.CeremonyTime, out rule);
        }
        if (rule != WeddingError.none) {
            ClearReservationAsk();
            return rule;
        }

        if (!session.TableMetadata.WeddingTable.Packages.TryGetValue(UnconfirmedReservation.PackageId, out WeddingPackage? package) ||
            !package.Halls.TryGetValue(UnconfirmedReservation.PackageHallId, out WeddingPackage.HallData? hallData)) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }

        if (!session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? partner)) {
            return WeddingError.s_wedding_result_err_same_field;
        }

        WeddingHall reservation = UnconfirmedReservation;
        if (!PayWeddingHall(partner, reservation.PackageId, hallData, reservationCouponUid, change: false, 0, db => db.CreateWeddingHall(reservation, Marriage),
                out WeddingHall? weddingHall, out WeddingError payError)) {
            return payError;
        }

        // The ask is answered once the hall is stored (a second yes paid and stored the hall again); a hall that
        // was not stored can be confirmed again. The partner's ask of the other direction ends with it.
        ClearHallAsks(partner);
        WeddingHall = weddingHall;
        partner.Session.Marriage.WeddingHall = weddingHall;

        partner.Session.Send(WeddingPacket.ConfirmReservation(WeddingHall));
        session.Send(WeddingPacket.ConfirmReservation(WeddingHall));

        session.ConditionUpdate(ConditionType.wedding_hall_reserve);
        partner.Session.ConditionUpdate(ConditionType.wedding_hall_reserve);

        return WeddingError.s_wedding_propose_ok;
    }

    // The payer is the partner who sent the reservation, so the coupon is the one their ReserveHall picked; it must
    // still be in the payer's bag, unexpired, and of the package's grade (it was only looked up by uid, so any coupon
    // paid any grade and the cancel gave back a coupon of the hall's grade). The
    // payer's merets and the hall row (storeHall) are stored together under the payer's account lock, through the
    // payer's own session (TrySavePurchase), or not at all: a hall that is not stored takes no merets and no coupon
    // (the merets used to be taken from the payer's session and never stored, and kept when the hall failed). This
    // runs on the field thread, where both partners' wedding packets and the payer's other field packets run.
    private bool PayWeddingHall(FieldPlayer partner, int packageId, WeddingPackage.HallData hallData, long couponUid, bool change, long differenceCost,
                                Func<GameStorage.Request, WeddingHall?> storeHall, [NotNullWhen(true)] out WeddingHall? stored, out WeddingError error) {
        if (change) {
            couponUid = 0;
        }
        (long cost, bool gifts) = WeddingHallPayRules.Pay(change, couponUid != 0, hallData.MeretCost, differenceCost);
        stored = null;
        if (couponUid != 0) {
            Item? coupon = partner.Session.Item.Inventory.Get(couponUid);
            if (coupon == null || !WeddingHallPayRules.CouponFits(coupon.Metadata.Property.Tag, coupon.IsExpired(), packageId)) {
                error = WeddingError.s_wedding_result_lack_coupon;
                return false;
            }
        }
        // The merets are checked and taken in one step before the save, so the save stores the paid balance; they are
        // shown (the Meret update, the merets spent) once the save is done, and given back when it fails. Before, the
        // balance was lowered and raised again by hand around the save, outside the wallet's lock: a meret change on
        // the payer's packet thread in between was undone, and a spend there made the take after the save throw with
        // the hall stored.
        if (cost > 0 && !partner.Session.Currency.TryTakeMeret(cost, notify: false)) {
            error = WeddingError.s_wedding_result_err_lack_meratal;
            return false;
        }
        WeddingHall? hall = null;
        // The coupon's bag row is stored with the hall (it was used up in memory only, so a crash before the next
        // save gave it back while the hall stayed reserved). The bag lets it go at the commit, still under the payer's
        // account lock, so no save of the payer comes between the stored row and the bag.
        bool couponTaken = false;
        // The reservation gifts' mail is stored with the hall too. Before, it was created after the hall's commit: a
        // crash in between kept the paid hall and lost the gifts.
        Mail? giftMail = null;
        bool saved = partner.Session.TrySavePurchase(db => {
            if (couponUid != 0 && !partner.Session.Item.Inventory.SaveConsumed(db, couponUid, 1)) {
                return false;
            }
            if ((hall = storeHall(db)) == null) {
                return false;
            }
            if (gifts && (giftMail = StoreReservationGifts(db, partner, hallData)) == null) {
                return false;
            }
            if (couponUid != 0) {
                db.AfterCommit(() => couponTaken = partner.Session.Item.Inventory.ConsumeStored(couponUid, 1));
            }
            return true;
        });
        if (!saved || hall == null) {
            partner.Session.Currency.ReturnMeret(cost);
            logger.Error("Wedding hall not stored, nothing paid: payer {CharacterId}, cost {Cost}", partner.Value.Character.Id, cost);
            error = WeddingError.s_wedding_result_err_system;
            return false;
        }
        if (cost > 0) {
            partner.Session.Currency.NotifyMeretTaken(cost);
        }
        if (couponUid != 0) {
            if (!couponTaken) {
                logger.Error("Wedding hall {HallId} stored, but its coupon {Uid} was not used up", hall.Id, couponUid);
            }
        }

        if (giftMail != null) {
            try {
                session.World.NotifyMail(partner.Value.Character.Id, giftMail.Id);
            } catch { /* ignored */
            }
        }

        stored = hall;
        error = WeddingError.none;
        return true;
    }

    // The reservation gifts' mail and its items, on db (in the hall's transaction); null when a write failed. The mail
    // is created empty and the items added one by one, since a mail created with items opens a transaction of its own.
    private Mail? StoreReservationGifts(GameStorage.Request db, FieldPlayer partner, WeddingPackage.HallData metadata) {
        Mail? mail = db.CreateMail(new Mail {
            ReceiverId = partner.Value.Character.Id,
            SenderId = partner.Value.Character.Id,
            Content = 40000008.ToString(), // Specific ID in string/systemmailcontent[locale].xml
            Type = MailType.System,
        });
        if (mail == null) {
            logger.Error("Failed to create mail for wedding hall reservation for {CharacterId}", partner.Value.Character.Id);
            return null;
        }

        // The reservation gifts are the hall's weddingItem rows, the ones the client's reservation page lists
        // (UIWeddingHallReservationPageSelect, m_items); the weddingCompleteItem rows come with the vow.
        foreach (WeddingPackage.HallData.Item rewardItem in metadata.Items) {
            Item? item = session.Field?.ItemDrop.CreateItem(rewardItem.ItemId, rewardItem.Rarity, rewardItem.Amount);
            if (item == null) {
                continue;
            }

            item = db.CreateItem(mail.Id, item);
            if (item == null) {
                logger.Error("Failed to create item for wedding hall reservation for {CharacterId}", partner.Value.Character.Id);
                return null;
            }

            mail.Items.Add(item);
        }
        return mail;
    }

    // The cancel of a reserved hall (Wedding 0x10, only from the partner who reserved it). The partner in the field is
    // asked (0x10, answered with 0x12); without the partner the client's no-refund box opens at once (0x11 reason
    // 0x22), as the client's text for it says: the partner is not there, so the cancel can only be without a coupon.
    public void CancelReservationRequest() {
        if (session.Field is null) return;
        WeddingError check = CheckEdit(session.CharacterId);
        if (check != WeddingError.none) {
            session.Send(WeddingPacket.Error(check));
            return;
        }

        if (!session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? fieldPartner)) {
            OfferNoRefund(WeddingReservationRules.NoRefundNoPartner);
            return;
        }

        noRefundHall = 0;
        fieldPartner.Session.Marriage.cancelAskedBy = session.CharacterId;
        fieldPartner.Session.Marriage.cancelAskedHall = WeddingHall.Id;
        session.Send(WeddingPacket.Error(WeddingError.s_wedding_result_send_wedding_hall_reservation_cancel));
        fieldPartner.Session.Send(WeddingPacket.RequestCancelReservation());
    }

    // The partner who reserved gets the no-refund box; only its answer (Wedding 0x11) cancels without a coupon.
    private void OfferNoRefund(WeddingError reason) {
        noRefundHall = WeddingHall.Id;
        session.Send(WeddingPacket.NoRefundCancelOffer(reason));
    }

    // The answer of the partner asked by Wedding 0x10 (9 yes, 10 no). Only a cancel this partner was asked for counts.
    // A no gives the one who asked the no-refund box (0x11 reason 10); the one who answered sees nothing, as the
    // client has no text for it.
    public WeddingError CancelReservationReply(WeddingError response) {
        if (session.Field is null) return WeddingError.s_wedding_result_err_system;
        // An ask about a hall since cancelled or changed is not answered.
        bool asked = cancelAskedBy != 0 && cancelAskedBy == Partner.CharacterId && cancelAskedHall != 0 && cancelAskedHall == WeddingHall.Id;
        cancelAskedBy = 0;
        cancelAskedHall = 0;
        if (!asked) {
            return WeddingError.none;
        }
        if (response != WeddingError.accept_reservation_cancel && response != WeddingError.decline_reservation_cancel) {
            return WeddingError.none;
        }
        if (!session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? fieldPartner)) {
            return WeddingError.s_wedding_result_err_same_field;
        }

        if (response == WeddingError.decline_reservation_cancel) {
            fieldPartner.Session.Marriage.OfferNoRefund(WeddingReservationRules.NoRefundDeclined);
            return WeddingError.none;
        }
        // The partner who asked is the one who reserved; the time limit may have passed while the box was open.
        WeddingError check = CheckEdit(Partner.CharacterId);
        if (check != WeddingError.none) {
            return check;
        }

        // Give coupon
        int couponItemId = WeddingHall.PackageId switch {
            1 => Constant.Grade1WeddingCouponItemId,
            2 => Constant.Grade2WeddingCouponItemId,
            3 => Constant.Grade3WeddingCouponItemId,
            _ => 0,
        };

        if (couponItemId == 0) {
            logger.Error("Failed to find coupon item for wedding hall {WeddingHallId}", WeddingHall.Id);
            return WeddingError.s_wedding_result_err_system;
        }

        // Made at its rank, as an item no source names a rarity for (Item.DefaultRarity).
        Item? coupon = session.Field?.ItemDrop.CreateItem(couponItemId);
        if (coupon == null) {
            logger.Error("Failed to create wedding coupon for {CharacterId}", session.CharacterId);
            return WeddingError.s_wedding_result_err_system;
        }

        using GameStorage.Request db = session.GameStorage.Context();

        // The guests are read and the row deleted under the row's lock, and the coupon mailed in the same
        // transaction: the coupon used to be mailed first and a failed delete only logged, so the couple kept the
        // hall and the coupon, and then a mail that failed after the delete lost the coupon. A hall that stays
        // sends no 0x13 and mails nothing; a coupon mail that fails keeps the hall.
        WeddingHall cancelled = WeddingHall;
        Mail? couponMail = null;
        Dictionary<long, long>? cancelGuests = db.CancelWeddingHall(cancelled.Id, () => StoreCancelCoupon(db, cancelled, coupon, out couponMail));
        if (cancelGuests == null || couponMail == null) {
            logger.Error("Failed to cancel wedding hall for {CharacterId}. Hall Id: {WeddingHallId}", session.CharacterId, cancelled.Id);
            return WeddingError.s_wedding_result_err_system;
        }

        WeddingHall = WeddingHall.Default;
        fieldPartner.Session.Marriage.WeddingHall = WeddingHall.Default;
        ClearHallAsks(fieldPartner);
        session.Send(WeddingPacket.AcceptCancelReservation());
        fieldPartner.Session.Send(WeddingPacket.AcceptCancelReservation());

        try {
            session.World.NotifyMail(cancelled.ReserverCharacterId, couponMail.Id);
        } catch { /* ignored */
        }
        MailGuests(db, cancelled, cancelGuests.Keys, WeddingGuestMail.Cancel);

        session.ConditionUpdate(ConditionType.wedding_hall_cancel);
        fieldPartner.Session.ConditionUpdate(ConditionType.wedding_hall_cancel);
        return WeddingError.none;
    }

    // The coupon of the cancelled hall's grade (40000013) to the partner who reserved it, written inside the
    // cancel's transaction (CancelWeddingHall): false keeps the hall.
    private bool StoreCancelCoupon(GameStorage.Request db, WeddingHall cancelled, Item coupon, out Mail? mail) {
        long receiverId = cancelled.ReserverCharacterId;
        mail = db.CreateMail(new Mail {
            ReceiverId = receiverId,
            SenderId = receiverId,
            Type = MailType.System,
            Content = 40000013.ToString(), // Specific ID in string/systemmailcontent[locale].xml
        });
        Item? stored = mail == null ? null : db.CreateItem(mail.Id, coupon);
        if (mail == null || stored == null) {
            logger.Error("Wedding hall {HallId} kept: its coupon {ItemId} could not be mailed to {CharacterId}", cancelled.Id, coupon.Id, receiverId);
            mail = null;
            return false;
        }

        mail.Items.Add(stored);
        return true;
    }

    // A hall stored, changed or cancelled ends both partners' 0x0D asks: an ask of the other direction left open
    // could be confirmed later, after a cancel or a ceremony that passed, and its asker paid for a second hall.
    private void ClearHallAsks(FieldPlayer? partner) {
        ClearReservationAsk();
        partner?.Session.Marriage.ClearReservationAsk();
    }

    // The answer to the no-refund box (Wedding 0x11: 9 yes, 10 no), only after the server opened it. Yes cancels
    // the hall without a coupon; the partner, when not in the field, is told through the world.
    public WeddingError CancelNoRefund(WeddingError response) {
        if (session.Field is null) return WeddingError.s_wedding_result_err_system;
        // A box opened for a hall since cancelled or changed is not answered.
        bool offered = noRefundHall != 0 && noRefundHall == WeddingHall.Id;
        noRefundHall = 0;
        if (!offered || response != WeddingError.accept_reservation_cancel) {
            return WeddingError.none;
        }
        WeddingError check = CheckEdit(session.CharacterId);
        if (check != WeddingError.none) {
            return check;
        }
        session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? fieldPartner);

        using GameStorage.Request db = session.GameStorage.Context();
        // The guests are read and the row deleted under the row's lock.
        // A hall that stays sends no 0x13 (a failed delete was only logged, and both were told it was cancelled).
        Dictionary<long, long>? cancelGuests = db.CancelWeddingHall(WeddingHall.Id);
        if (cancelGuests == null) {
            logger.Error("Failed to delete wedding hall for {CharacterId}. Hall Id: {WeddingHallId}", session.CharacterId, WeddingHall.Id);
            return WeddingError.s_wedding_result_err_system;
        }
        MailGuests(db, WeddingHall, cancelGuests.Keys, WeddingGuestMail.Cancel);

        session.Send(WeddingPacket.AcceptCancelReservation());
        WeddingHall = WeddingHall.Default;
        ClearHallAsks(fieldPartner);
        session.ConditionUpdate(ConditionType.wedding_hall_cancel);
        if (fieldPartner != null) {
            fieldPartner.Session.Send(WeddingPacket.AcceptCancelReservation());
            fieldPartner.Session.Marriage.WeddingHall = WeddingHall.Default;
            fieldPartner.Session.ConditionUpdate(ConditionType.wedding_hall_cancel);
        } else {
            try {
                session.World.Marriage(new MarriageRequest {
                    ReceiverId = Partner.CharacterId,
                    RemoveWeddingHall = new MarriageRequest.Types.RemoveWeddingHall(),
                });
            } catch { /* not online */ }
        }

        return WeddingError.none;
    }

    public WeddingError ChangeReservationRequest(WeddingHall hall) {
        if (session.Field is null) return WeddingError.s_wedding_result_err_system;
        if (WeddingHall.Id == 0) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }

        if (!session.TableMetadata.WeddingTable.Packages.TryGetValue(hall.PackageId, out WeddingPackage? unconfirmedPackage) ||
            !unconfirmedPackage.Halls.TryGetValue(hall.PackageHallId, out WeddingPackage.HallData? unconfirmedHallData)) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }

        if (!session.TableMetadata.WeddingTable.Packages.TryGetValue(WeddingHall.PackageId, out WeddingPackage? currentWeddingPackage) ||
            !currentWeddingPackage.Halls.TryGetValue(WeddingHall.PackageHallId, out WeddingPackage.HallData? currentHallData)) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }

        // The client's order (WeddingProxy::CheckReservationChange): no lower grade (0x24), not the same
        // reservation (0x2c), then the cancel's tests.
        if (unconfirmedHallData.Tier < currentHallData.Tier) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }
        if (WeddingReservationRules.SameReservation(WeddingHall, hall)) {
            return WeddingError.s_wedding_result_already_same_reservation;
        }
        WeddingError check = CheckEdit(session.CharacterId);
        if (check != WeddingError.none) {
            return check;
        }

        long cost = GetWeddingHallChangeCost(currentHallData, unconfirmedHallData);
        if (session.Currency.CanAddMeret(-cost) != -cost) {
            return WeddingError.s_wedding_result_err_lack_meratal;
        }

        // The time is tested only when it changes: the stored row holds the time kept, so the test would find it taken.
        if (hall.CeremonyTime != WeddingHall.CeremonyTime && !ValidHallTime(hall.CeremonyTime, out WeddingError error)) {
            return error;
        }

        if (!session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? partnerPlayer)) {
            return WeddingError.s_wedding_result_err_same_field;
        }

        // Only the asked partner keeps the change, apart from a 0x0D ask (the one who asked wrote it into their own
        // reservation ask too), with the hall it changes.
        partnerPlayer.Session.Marriage.changeReservation = hall;
        partnerPlayer.Session.Marriage.changeAskedBy = session.CharacterId;
        partnerPlayer.Session.Marriage.changeAskedHall = WeddingHall.Id;

        partnerPlayer.Session.Send(WeddingPacket.ReservationChangeRequest(hall, cost));
        return WeddingError.s_wedding_result_send_wedding_hall_reservation_change;
    }

    // The answer of the partner asked by Wedding 0x14 (0xb yes, 0xc no). The client reads no decline (no 0x15
    // reader), so a no sends nothing.
    public WeddingError ChangeReservationReply(WeddingError response) {
        if (session.Field is null) return WeddingError.s_wedding_result_err_system;
        // An ask about a hall since cancelled or changed is not answered.
        WeddingHall? reservation = changeReservation;
        bool asked = changeAskedBy != 0 && changeAskedBy == Partner.CharacterId && changeAskedHall != 0 && changeAskedHall == WeddingHall.Id;
        changeAskedBy = 0;
        changeAskedHall = 0;
        changeReservation = null;
        if (!asked || response != WeddingError.accept_reservation_change || reservation == null) {
            return WeddingError.none;
        }

        if (!session.TableMetadata.WeddingTable.Packages.TryGetValue(reservation.PackageId, out WeddingPackage? package) ||
            !package.Halls.TryGetValue(reservation.PackageHallId, out WeddingPackage.HallData? hallData)) {
            return WeddingError.s_wedding_result_err_invalid_wedding_hall;
        }

        // The change's tests are run again at the yes, for the partner who asked: the limits may have passed, or the
        // new time been taken, while the box was open.
        WeddingError check = CheckEdit(Partner.CharacterId);
        if (check == WeddingError.none && reservation.CeremonyTime != WeddingHall.CeremonyTime) {
            ValidHallTime(reservation.CeremonyTime, out check);
        }
        if (check != WeddingError.none) {
            return check;
        }

        if (!session.Field.TryGetPlayerById(Partner.CharacterId, out FieldPlayer? partner)) {
            return WeddingError.s_wedding_result_err_same_field;
        }

        if (!session.TableMetadata.WeddingTable.Packages.TryGetValue(WeddingHall.PackageId, out WeddingPackage? currentWeddingPackage) ||
            !currentWeddingPackage.Halls.TryGetValue(WeddingHall.PackageHallId, out WeddingPackage.HallData? currentHallData)) {
            logger.Error("Failed to find current wedding hall data for {CharacterId}", session.CharacterId);
            return WeddingError.s_wedding_result_err_system;
        }

        long differenceCost = GetWeddingHallChangeCost(currentHallData, hallData);

        // The changed hall is stored as a new row that keeps the guests of the old one; the read of the
        // guests, the delete and the new row are one transaction under the old row's lock, the payment's.
        WeddingHall before = WeddingHall;
        if (!PayWeddingHall(partner, reservation.PackageId, hallData, 0, change: true, differenceCost, db => db.ChangeWeddingHall(before.Id, reservation, Marriage),
                out WeddingHall? weddingHall, out WeddingError payError)) {
            return payError;
        }

        using GameStorage.Request db = session.GameStorage.Context();

        WeddingHall = weddingHall;
        partner.Session.Marriage.WeddingHall = weddingHall;
        ClearHallAsks(partner);
        if (WeddingInviteRules.ChangeMail(before, weddingHall)) {
            MailGuests(db, weddingHall, weddingHall.GuestList.Keys, WeddingGuestMail.Change);
        }
        session.Send(WeddingPacket.ReservationChanged(WeddingHall, differenceCost));
        partner.Session.Send(WeddingPacket.ReservationChanged(WeddingHall, differenceCost));
        // "Change your wedding hall reservation {0} times" (23100425): both of the couple, as the reservation.
        session.ConditionUpdate(ConditionType.wedding_hall_change);
        partner.Session.ConditionUpdate(ConditionType.wedding_hall_change);

        return WeddingError.none;
    }

    private long GetWeddingHallChangeCost(WeddingPackage.HallData currentHallData, WeddingPackage.HallData unconfirmedHallData) {
        return Math.Max(0, unconfirmedHallData.MeretCost - currentHallData.MeretCost);
    }

    #region PlayerInfo Events
    private void BeginListen(MarriagePartner partner) {
        if (Marriage.Id == 0) {
            return;
        }
        // Clean up previous token if necessary
        if (partner.TokenSource != null) {
            logger.Warning("BeginListen called on Member {Id} that was already listening", partner.CharacterId);
            EndListen(partner);
        }

        partner.TokenSource = CancellationTokenSource.CreateLinkedTokenSource(tokenSource.Token);
        CancellationToken token = partner.TokenSource.Token;
        var listener = new PlayerInfoListener(UpdateField.Marriage, (type, info) => SyncUpdate(token, partner.CharacterId, type, info));
        session.PlayerInfo.Listen(partner.Info!.CharacterId, listener);
    }

    private void EndListen(MarriagePartner partner) {
        partner.TokenSource?.Cancel();
        partner.TokenSource?.Dispose();
        partner.TokenSource = null;
    }

    private bool SyncUpdate(CancellationToken cancel, long id, UpdateField type, IPlayerInfo info) {
        if (cancel.IsCancellationRequested || Marriage.Id == 0) {
            return true;
        }

        MarriagePartner? partner = Marriage.Partner1.CharacterId == id ? Marriage.Partner1 :
            Marriage.Partner2.CharacterId == id ? Marriage.Partner2 : null;
        if (partner == null) {
            return true;
        }

        bool wasOnline = partner.Info!.Online;
        string name = partner.Info.Name;
        partner.Info.Update(type, info);

        if (name != partner.Info.Name || wasOnline != partner.Info.Online) {
            session.Send(WeddingPacket.UpdateMarriage(Marriage));
        }
        return false;
    }
    #endregion
}
