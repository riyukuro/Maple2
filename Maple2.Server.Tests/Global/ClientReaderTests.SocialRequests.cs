using System;
using System.Collections.Generic;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;

namespace Maple2.Server.Tests.Global;

// What the client sends for guild, party, club, group chat, friends, mail, mentoring and marriage, read the way the handler
// reads it: its mode in the Korean numbering, then the fields to the last byte.
public partial class ClientReaderTests {
    private static readonly GuildInviteInfo GuildInvitation = new() { GuildId = 7, GuildName = "Guild", Mark = "emblem.dds", Inviter = "Member", Invitee = "Second" };

    private static IEnumerable<TestCaseData> SocialRequests() {
        // Fields: b byte, s short, i int, l long, w text.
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
                'w' => reader.ReadUnicodeString(),
                _ => throw new ArgumentException(fields),
            };
        }
        AtEnd(reader);
        Assert.That(value, Is.EqualTo(last));
    }
}
