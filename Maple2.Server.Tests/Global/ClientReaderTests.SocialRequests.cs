using System;
using System.Collections.Generic;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Tools.Extensions;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ClientBuddyRequest = Ms2.Net.Packets.BuddyRequest;
using ClientMentoringRequest = Ms2.Net.Packets.MentoringRequest;
using ClientPartySearchRequest = Ms2.Net.Packets.PartySearchRequest;

namespace Maple2.Server.Tests.Global;

// What the client sends for guild, party, club, group chat, friends, mail, mentoring and marriage, read the way the handler
// reads it: its mode in the Korean numbering, then the fields to the last byte.
public partial class ClientReaderTests {
    private static readonly GuildInviteInfo GuildInvitation = new() { GuildId = 7, GuildName = "Guild", Mark = "emblem.dds", Inviter = "Member", Invitee = "Second" };

    private static IEnumerable<TestCaseData> SocialRequests() {
        // Fields: b byte, s short, i int, l long, f float, w text, h the hall of a reservation.
        static TestCaseData Case(IOutPacket packet, RecvOp op, byte mode, string fields = "", object? last = null) =>
            new TestCaseData(packet, op, mode, fields, last).SetName($"SocialRequest_{op}_{packet.GetType().Name}({mode})");

        yield return Case(new GuildCreateRequest("Guild"), RecvOp.Guild, 1, "w", "Guild");
        yield return Case(new GuildBreakRequest(), RecvOp.Guild, 2);
        yield return Case(new GuildInviteRequest("Second"), RecvOp.Guild, 3, "w", "Second");
        yield return Case(new GuildInviteAnswerRequest(GuildInvitation, true), RecvOp.Guild, 5, "lwwwwb", (byte) 1);
        yield return Case(new GuildLeaveRequest(), RecvOp.Guild, 7);
        yield return Case(new GuildExpelRequest("Second"), RecvOp.Guild, 8, "w", "Second");
        yield return Case(new GuildMemberGradeRequest("Second", 3), RecvOp.Guild, 10, "wb", (byte) 3);
        yield return Case(new GuildMemoRequest("memo"), RecvOp.Guild, 13, "w", "memo");
        yield return Case(new GuildAttendRequest(), RecvOp.Guild, 15);
        yield return Case(new GuildChangeMasterRequest("Second"), RecvOp.Guild, 63, "w", "Second");
        yield return Case(new GuildTextRequest(1, "notice"), RecvOp.Guild, 64, "bw", "notice");
        yield return Case(new GuildExtendCapacityRequest(), RecvOp.Guild, 66);
        yield return Case(new GuildGradeRequest(2, new GuildGrade(2, "Jr", 5)), RecvOp.Guild, 67, "bbwi", 5);
        yield return Case(new GuildPropensityRequest(1, 3), RecvOp.Guild, 68, "bi", 3);
        yield return Case(new GuildMailRequest("title", "body"), RecvOp.Guild, 71, "ww", "body");
        yield return Case(new GuildPvpHistoryRequest(9), RecvOp.Guild, 74, "l", 9L);
        yield return Case(new GuildPvpSeasonHistoryRequest(), RecvOp.Guild, 75);
        yield return Case(new GuildJoinRequestSend(7), RecvOp.Guild, 82, "l", 7L);
        yield return Case(new GuildJoinCancelRequest(6), RecvOp.Guild, 83, "l", 6L);
        yield return Case(new GuildRespondRequest(6, true), RecvOp.Guild, 84, "lb", (byte) 1);
        yield return Case(new GuildListRequestsRequest(), RecvOp.Guild, 85);
        yield return Case(new GuildMyRequestsRequest(), RecvOp.Guild, 86);
        yield return Case(new GuildSearchRequest(3, 2), RecvOp.Guild, 87, "ii", 2);
        yield return Case(new GuildSearchByNameRequest("Guild"), RecvOp.Guild, 88, "w", "Guild");
        yield return Case(new GuildSkillUseRequest(10001), RecvOp.Guild, 90, "i", 10001);
        yield return Case(new GuildPersonalSkillUseRequest(1), RecvOp.Guild, 91, "i", 1);
        yield return Case(new GuildSkillUpgradeRequest(10001), RecvOp.Guild, 92, "i", 10001);
        yield return Case(new GuildEventOpenRequest(2), RecvOp.Guild, 99, "i", 2);
        yield return Case(new GuildEventJoinRequest(2), RecvOp.Guild, 100, "i", 2);
        yield return Case(new GuildHouseUpgradeRequest(4), RecvOp.Guild, 101, "i", 4);
        yield return Case(new GuildHouseThemeRequest(4), RecvOp.Guild, 102, "i", 4);
        yield return Case(new GuildHouseEnterRequest(), RecvOp.Guild, 103);
        yield return Case(new GuildStorageGiftRequest(new GuildStorageItem(20000001, 3, 5, false, false, false, true), "Second"), RecvOp.Guild, 109, "isibbbbw", "Second");
        yield return Case(new GuildStorageHistoryRequest(), RecvOp.Guild, 112);
        yield return Case(new GuildDonateRequest(2), RecvOp.Guild, 113, "i", 2);
        yield return Case(new GuildNpcUpgradeRequest(1), RecvOp.Guild, 114, "i", 1);
        yield return Case(new GuildVsGameRegisterRequest(), RecvOp.Guild, 115);
        yield return Case(new GuildVsGameUnregisterRequest(), RecvOp.Guild, 116);
        yield return Case(new GuildVsGameEnterRequest(), RecvOp.Guild, 120);

        yield return Case(new PartyInviteRequest("Second"), RecvOp.Party, 1, "w", "Second");
        yield return Case(new PartyLeaveRequest(), RecvOp.Party, 3);
        yield return Case(new PartyKickRequest(23), RecvOp.Party, 4, "l", 23L);
        yield return Case(new PartyLeaderChangeRequest("Second"), RecvOp.Party, 17, "w", "Second");
        yield return Case(new PartyRecruitJoinRequest(9, "Member", 31), RecvOp.Party, 23, "iwl", 31L);
        yield return Case(new PartyVoteKickRequest(23), RecvOp.Party, 45, "l", 23L);
        yield return Case(new PartyReadyCheckRequest(), RecvOp.Party, 46);
        yield return Case(new PartyVoteAnswer(4, true), RecvOp.Party, 48, "ib", (byte) 1);

        yield return Case(new ClubCreateRequest("Club"), RecvOp.Club, 1, "w", "Club");
        yield return Case(new ClubInviteRequest(41, "Second"), RecvOp.Club, 6, "lw", "Second");
        yield return Case(new ClubChangeLeaderRequest(41, "Second"), RecvOp.Club, 12, "lw", "Second");
        yield return Case(new ClubRenameRequest(41, "New"), RecvOp.Club, 14, "lw", "New");

        yield return Case(new GroupChatCreateRequest("Second"), RecvOp.GroupChat, 1, "w", "Second");
        yield return Case(new GroupChatInviteRequest("Second", 8), RecvOp.GroupChat, 2, "wi", 8);
        yield return Case(new GroupChatTalkRequest("text", 8), RecvOp.GroupChat, 10, "wi", 8);

        yield return Case(new MailListRequest(), RecvOp.Mail, 0);
        yield return Case(new MailSendRequest("Second", "title", "body"), RecvOp.Mail, 1, "www", "body");
        yield return Case(new MailReadRequest(61), RecvOp.Mail, 2, "l", 61L);
        yield return Case(new MailCollectRequest(61), RecvOp.Mail, 11, "l", 61L);
        yield return Case(new MailDeleteRequest([61, 62]), RecvOp.Mail, 13, "ill", 62L);
        yield return Case(new MailReadListRequest([61, 62]), RecvOp.Mail, 18, "ill", 62L);
        yield return Case(new MailCollectListRequest([61, 62]), RecvOp.Mail, 19, "ill", 62L);

        yield return Case(ClientBuddyRequest.Invite("Second", "hello"), RecvOp.Buddy, 2, "ww", "hello");
        yield return Case(ClientBuddyRequest.Accept(51), RecvOp.Buddy, 3, "l", 51L);
        yield return Case(ClientBuddyRequest.Decline(51), RecvOp.Buddy, 4, "l", 51L);
        yield return Case(ClientBuddyRequest.Block(51, "Second", "why"), RecvOp.Buddy, 5, "lww", "why");
        yield return Case(ClientBuddyRequest.Unblock(51), RecvOp.Buddy, 6, "l", 51L);
        yield return Case(ClientBuddyRequest.Remove(51), RecvOp.Buddy, 7, "l", 51L);
        yield return Case(ClientBuddyRequest.EditMemo(51, "Second", "why"), RecvOp.Buddy, 10, "lww", "why");
        yield return Case(ClientBuddyRequest.Cancel(51), RecvOp.Buddy, 17, "l", 51L);
        yield return Case(new BuddyAutoRejectRequest(true), RecvOp.Buddy, 20, "i", 1);

        yield return Case(ClientMentoringRequest.Reward(), RecvOp.Mentor, 0);
        yield return Case(ClientMentoringRequest.MentorList(), RecvOp.Mentor, 2, "i", 0);
        yield return Case(ClientMentoringRequest.AssignMentee(), RecvOp.Mentor, 4);
        yield return Case(ClientMentoringRequest.Invite(23, "Second"), RecvOp.Mentor, 5, "lw", "Second");
        yield return Case(ClientMentoringRequest.Accept(71), RecvOp.Mentor, 6, "l", 71L);
        yield return Case(ClientMentoringRequest.Decline(71), RecvOp.Mentor, 7, "l", 71L);
        yield return Case(ClientMentoringRequest.AssignMentor(), RecvOp.Mentor, 8);
        yield return Case(ClientMentoringRequest.Load(), RecvOp.Mentor, 9);

        yield return Case(new PartyRecruitRegisterRequest("Listing", true, 6), RecvOp.PartySearch, 0, "wbi", 6);
        yield return Case(new PartyRecruitRemoveRequest(), RecvOp.PartySearch, 1);
        yield return Case(new ClientPartySearchRequest(1, 2, 3, "text", 4, 12), RecvOp.PartySearch, 2, "iibwii", 12);

        yield return Case(new BuddyBadgeModeRequest(0, 23), RecvOp.BuddyBadge, 0, "l", 23L);
        yield return Case(new BuddyBadgeModeRequest(1, 23), RecvOp.BuddyBadge, 1, "l", 23L);
        yield return Case(new BuddyBadgeNewcomerRequest(22, 23), RecvOp.BuddyBadge, 2, "ll", 23L);
        yield return Case(new BuddyBadgeNameRequest(23), RecvOp.BuddyBadge, 3, "l", 23L);

        yield return Case(new BuddyEmoteInviteRequest(90200001, 23), RecvOp.BuddyEmote, 0, "il", 23L);
        yield return Case(new BuddyEmoteInviteReceived(23), RecvOp.BuddyEmote, 1, "l", 23L);
        yield return Case(new BuddyEmoteRefuse(23, 3), RecvOp.BuddyEmote, 2, "lb", (byte) 3);
        yield return Case(new BuddyEmoteAccept(90200001, 23, default, default, 90), RecvOp.BuddyEmote, 3, "ilfffffff", 90f);
        yield return Case(new BuddyEmoteDecline(90200001, 23), RecvOp.BuddyEmote, 4, "il", 23L);
        yield return Case(new BuddyEmoteCancel(90200001, 23), RecvOp.BuddyEmote, 6, "il", 23L);

        yield return Case(new ChatStickerListRequest([3, 4]), RecvOp.ChatSticker, 1, "iii", 4);
        yield return Case(ChatStickerRequest.Send(30, "window", 8), RecvOp.ChatSticker, 3, "iwb", (byte) 8);
        yield return Case(ChatStickerRequest.SendInGroup(30, "window"), RecvOp.ChatSticker, 4, "iw", "window");
        yield return Case(ChatStickerRequest.SetFavorite(30, true), RecvOp.ChatSticker, 5, "i", 30);
        yield return Case(ChatStickerRequest.SetFavorite(30, false), RecvOp.ChatSticker, 6, "i", 30);

        yield return Case(PremiumClubRequest.LoadClaimedItems(), RecvOp.PremiumClub, 1);
        yield return Case(PremiumClubRequest.ClaimItem(5), RecvOp.PremiumClub, 2, "i", 5);
        yield return Case(PremiumClubRequest.LoadGoods(), RecvOp.PremiumClub, 3);
        yield return Case(PremiumClubRequest.PurchaseGoods(6), RecvOp.PremiumClub, 4, "i", 6);

        yield return Case(SuperWorldChatRequest.Select(20300078), RecvOp.SuperWorldChat, 0, "i", 20300078);
        yield return Case(SuperWorldChatRequest.Clear(), RecvOp.SuperWorldChat, 1);
        yield return Case(new WeddingBillboardRequest(), RecvOp.WeddingBillboard, 4, "i", 0);

        yield return Case(WeddingAction.ProposeTo("Second"), RecvOp.Wedding, 3, "w", "Second");
        yield return Case(WeddingAction.ReplyPropose(2, 23), RecvOp.Wedding, 4, "sl", 23L);
        yield return Case(WeddingAction.CancelPropose(23), RecvOp.Wedding, 5, "l", 23L);
        yield return Case(new WeddingRequest(WeddingRequest.Divorce), RecvOp.Wedding, 7);
        yield return Case(WeddingAction.ReplyDivorce(true), RecvOp.Wedding, 9, "s", (short) 13);
        yield return Case(WeddingAction.Reserve(1, 2, 3000, true, true), RecvOp.Wedding, 13, "hb", (byte) 1);
        yield return Case(WeddingAction.Answer7Or8(14, true), RecvOp.Wedding, 14, "s", (short) 7);
        yield return Case(WeddingAction.Cancel(), RecvOp.Wedding, 16);
        yield return Case(WeddingAction.Answer7Or8(17, true), RecvOp.Wedding, 17, "s", (short) 9);
        yield return Case(WeddingAction.Answer7Or8(18, false), RecvOp.Wedding, 18, "s", (short) 10);
        yield return Case(WeddingAction.Change(1, 2, 3000, true), RecvOp.Wedding, 20, "h", (1, 2, 3000L, true));
        yield return Case(WeddingAction.Answer7Or8(21, true), RecvOp.Wedding, 21, "s", (short) 11);
        yield return Case(WeddingAction.Enter(81), RecvOp.Wedding, 26, "l", 81L);
        yield return Case(WeddingAction.Find("Second"), RecvOp.Wedding, 27, "w", "Second");
        yield return Case(WeddingAction.Invite([new WeddingGuest(1, 12, 23, "Second")]), RecvOp.Wedding, 28, "isllw", "Second");
        yield return Case(WeddingAction.ReplyMutualAgree(2, true), RecvOp.Wedding, 30, "bb", (byte) 1);
        yield return Case(new WeddingRequest(WeddingRequest.CoupleMessage, "text"), RecvOp.Wedding, 34, "w", "text");
        yield return Case(new WeddingRequest(WeddingRequest.SkillItem, null, 90000001), RecvOp.Wedding, 37, "i", 90000001);
    }

    [Test]
    public void UserChatRequest_IsReadToTheEnd() {
        ByteReader reader = Request(new UserChatRequest((int) ChatType.Club, "text", "Second", 41), RecvOp.UserChat);

        Assert.That((reader.Read<ChatType>(), reader.ReadUnicodeString(), reader.ReadUnicodeString(), reader.ReadLong()),
            Is.EqualTo((ChatType.Club, "text", "Second", 41L)));
        AtEnd(reader);
    }

    [TestCaseSource(nameof(SocialRequests))]
    public void SocialRequest(IOutPacket packet, RecvOp op, byte mode, string fields, object? last) {
        ByteReader reader = packet is IProfileOutPacket own ? Request(own, op) : Request(packet, op);
        Assert.That(reader.ReadByte(), Is.EqualTo(mode));
        object? value = null;
        foreach (char field in fields) {
            value = field switch {
                'b' => reader.ReadByte(),
                's' => reader.ReadShort(),
                'i' => reader.ReadInt(),
                'l' => reader.ReadLong(),
                'f' => reader.ReadFloat(),
                'h' => Hall(reader.ReadClass<WeddingHall>()),
                'w' => reader.ReadUnicodeString(),
                _ => throw new ArgumentException(fields),
            };
        }
        AtEnd(reader);
        Assert.That(value, Is.EqualTo(last));
        return;

        static (int, int, long, bool) Hall(WeddingHall hall) => (hall.PackageId, hall.PackageHallId, hall.CeremonyTime, hall.Public);
    }
}
