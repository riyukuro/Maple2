using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.GroupChat;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ClientBlockPacket = Ms2.Net.Packets.AdminBlockPacket;
using ClientClubPacket = Ms2.Net.Packets.ClubPacket;
using ClientWeddingPacket = Ms2.Net.Packets.WeddingPacket;
using ClientPartyMessage = Ms2.Net.Packets.PartyMessage;
using ClubPacket = Maple2.Server.Game.Packets.ClubPacket;
using ModelAccountBlock = Maple2.Model.Game.AccountBlock;
using ModelClubInvite = Maple2.Model.Game.Club.ClubInvite;
using ModelClubMember = Maple2.Model.Game.Club.ClubMember;
using ModelGroupChat = Maple2.Model.Game.GroupChat.GroupChat;
using ModelGroupChatMember = Maple2.Model.Game.GroupChat.GroupChatMember;
using ModelParty = Maple2.Model.Game.Party.Party;
using ModelPartyMember = Maple2.Model.Game.Party.PartyMember;
using ModelPartySearch = Maple2.Model.Game.Party.PartySearch;
using ModelPartyVote = Maple2.Model.Game.Party.PartyVote;
using WeddingPacket = Maple2.Server.Game.Packets.WeddingPacket;

namespace Maple2.Server.Tests.Global;

// Party, party listing, clubs, group chat, friends, mail, mentoring, marriage and account blocks: every answer the server builds,
// read by the client's reader to its last byte, with a value from the end of the packet compared.
public partial class ClientReaderTests {
    private static ModelPartySearch Listing() => new(31, "Listing", 6) {
        PartyId = 9,
        LeaderName = "Member",
        CreationTime = 5000,
        NoApproval = true,
        MemberCount = 2,
        LeaderAccountId = 11,
        LeaderCharacterId = 22,
    };

    private static ModelPartyMember PartyMate(long characterId = 22, string name = "Member") => new() {
        PartyId = 9,
        Info = SocialPlayer(characterId, name),
        JoinTime = 1000,
    };

    private static ModelParty SocialParty() {
        ModelPartyMember leader = PartyMate();
        var party = new ModelParty(9, leader) { Search = Listing() };
        party.Members.TryAdd(22, leader);
        party.Members.TryAdd(23, PartyMate(23, "Second"));
        return party;
    }

    private static ClientPartyMessage ReadParty(ByteWriter packet) {
        ByteReader reader = Wire(packet, Inbound.Party);
        ClientPartyMessage read = ClientPartyMessage.Read(reader, Client);
        AtEnd(reader);
        return read;
    }

    [Test]
    public void PartyRecord() {
        var read = (PartyInfo) ReadParty(PartyPacket.Load(SocialParty()));
        Assert.Multiple(() => {
            Assert.That((read.PartyId, read.LeaderId, read.Members.Count), Is.EqualTo((9, 22L, 2)));
            Assert.That(read.Members.Select(member => member.User.Name), Is.EquivalentTo(new[] { "Member", "Second" }));
            Assert.That(read.Members.Select(member => member.User.GearScore), Is.All.EqualTo(1234));
            Assert.That((read.Recruit.Id, read.Recruit.Title, read.Recruit.Created), Is.EqualTo((31L, "Listing", 5000L)));
        });
    }

    private static IEnumerable<TestCaseData> PartyAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<ClientPartyMessage, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"PartyAnswer_{name}");
        yield return Case("Error", () => PartyPacket.Error(PartyError.s_party_err_full, "Name"), m => m, new PartyResult(2, "Name"));
        yield return Case("Joined", () => PartyPacket.Joined(PartyMate()), m => ((PartyJoin) m).User.CharacterId, 22L);
        yield return Case("Leave", () => PartyPacket.Leave(22, true), m => m, new PartyLeave(22, true));
        yield return Case("Kicked", () => PartyPacket.Kicked(22), m => m, new PartyKick(22));
        yield return Case("NotifyLogin", () => PartyPacket.NotifyLogin(PartyMate()), m => ((PartyOnline) m).User.Name, "Member");
        yield return Case("NotifyLogout", () => PartyPacket.NotifyLogout(22), m => m, new PartyOffline(22));
        yield return Case("Disband", PartyPacket.Disband, m => m, new PartyDisband());
        yield return Case("NotifyUpdateLeader", () => PartyPacket.NotifyUpdateLeader(22), m => m, new PartyLeaderChange(22));
        yield return Case("Invite", () => PartyPacket.Invite(9, "Name"), m => m, new PartyInvite("Name", 9));
        yield return Case("Update", () => PartyPacket.Update(PartyMate()), m => (m.Mode, ((PartyMemberUpdate) m).User.Name), (0xc, "Member"));
        yield return Case("UpdateDungeonInfo", () => PartyPacket.UpdateDungeonInfo(PartyMate()), m => ((PartyMemberCounters) m).CharacterId, 22L);
        yield return Case("GearScore", PartyPacket.Unknown1, m => m.Mode, 0xf);
        yield return Case("Tombstone", () => PartyPacket.Tombstone(22, true), m => ((PartyMemberResult) m).CharacterId, 22L);
        yield return Case("UpdateStats", () => PartyPacket.UpdateStats(PartyMate()), m => ((PartyMemberFlags) m).CharacterId, 22L);
        yield return Case("PartyNotice", () => PartyPacket.PartyNotice(PartyMessage_Expired, "Name"), m => ((PartyNotice) m).Key, "s_party_vote_expired");
        yield return Case("NoticeWithSound", () => PartyPacket.NoticeWithSound(new InterfaceText("text"), "sound"), m => ((PartyNoticeWithSound) m).Sound, "sound");
        yield return Case("DungeonReset", () => PartyPacket.DungeonReset(true, 5), m => ((PartyMatchDungeonChange) m).DungeonId, 5);
        yield return Case("Listing", () => PartyPacket.LoadPartySearchListing(SocialParty()), m => ((PartyRecruitUpdate) m).Recruit.Created, 5000L);
        yield return Case("PartySearch", () => PartyPacket.PartySearch(3, true), m => m.Mode, 0x1e);
        yield return Case("PartySearchDungeon", PartyPacket.PartySearchDungeon, m => m, new PartyDungeonMatchConfirm());
        yield return Case("DungeonRecord", PartyPacket.DungeonRecord, m => m.Mode, 0x23);
        yield return Case("MemberNotice", () => PartyPacket.MemberNotice(22, "Name", new InterfaceText("text")), m => ((PartyChatNotice) m).Name, "Name");
        yield return Case("DungeonHelperCooldown", () => PartyPacket.DungeonHelperCooldown(700), m => m, new PartyFindDungeonCooldown(700));
        yield return Case("JoinRequest", () => PartyPacket.JoinRequest("Name"), m => m, new PartyInviteSent("Name"));
        yield return Case("StartVoteKick", () => PartyPacket.StartVote(new ModelPartyVote(PartyVoteType.Kick, [22L, 23L], 22) {
            Id = 4,
            TargetMember = PartyMate(23, "Second"),
            EndTime = 6000,
        }), m => (((PartyVoteStart) m).Vote.Participants.Count, ((PartyVoteStart) m).Vote.Target, ((PartyVoteStart) m).Vote.Name), (2, 23L, "Second"));
        yield return Case("StartVoteReady", () => PartyPacket.StartVote(new ModelPartyVote(PartyVoteType.ReadyCheck, [22L, 23L], 22) {
            Id = 4,
            EndTime = 6000,
        }), m => (((PartyVoteStart) m).Vote.Id, ((PartyVoteStart) m).Vote.Expires), (4, 6000L));
        yield return Case("ReadyCheck", () => PartyPacket.ReadyCheck(22, true), m => m, new PartyVoteReply(22, true));
        yield return Case("EndVote", PartyPacket.EndVote, m => m, new PartyVoteEnd());
        // Number 0x36 of the global client, 0x37 of the Korean one.
        yield return Case("SurvivalPartySearch", () => PartyPacket.SurvivalPartySearch(true, false), m => m, new PartySurvivalSquadRegister(true, false));
    }

    private const Maple2.Model.Enum.PartyMessage PartyMessage_Expired = Maple2.Model.Enum.PartyMessage.s_party_vote_expired;

    [TestCaseSource(nameof(PartyAnswers))]
    public void PartyAnswer(Func<ByteWriter> packet, Func<ClientPartyMessage, object> value, object expected) {
        Assert.That(value(ReadParty(packet())), Is.EqualTo(expected));
    }

    // The global client has no such mode: its dispatcher ends at 0x36.
    [Test]
    public void PartyDungeonRoom_IsNotSent() {
        Assert.That(WireNumbers.HasGms2(PartyPacket.DungeonRoomCreate(5).ToArray(), out _), Is.False);
    }

    [Test]
    public void PartyListing() {
        PartySearchMessage Read(ByteWriter packet) {
            ByteReader reader = Wire(packet, Inbound.PartySearch);
            PartySearchMessage read = PartySearchMessage.Read(reader);
            AtEnd(reader);
            return read;
        }

        Assert.Multiple(() => {
            Assert.That(((PartyRecruitRegistered) Read(PartySearchPacket.Add(Listing()))).Recruit.LeaderCharacterId, Is.EqualTo(22));
            Assert.That(Read(PartySearchPacket.Remove(31)), Is.EqualTo(new PartyRecruitRemoved(31)));
            Assert.That(((PartySearchResults) Read(PartySearchPacket.Load([Listing(), Listing()]))).Recruits.Select(entry => entry.Created), Is.EqualTo(new[] { 5000L, 5000L }));
            Assert.That(((Ms2.Net.Packets.PartySearchError) Read(PartySearchPacket.Error(Maple2.Model.Error.PartySearchError.s_partysearch_err_server_not_chief))).Mode, Is.EqualTo(4));
        });
    }

    private static ModelClubMember ClubMate(string name = "Member") => new() { ClubId = 41, Info = SocialPlayer(name: name), JoinTime = 1000 };

    private static Maple2.Model.Game.Club.Club SocialClub() {
        ModelClubMember leader = ClubMate();
        var club = new Maple2.Model.Game.Club.Club(41, "Club", leader) { CreationTime = 900, State = ClubState.Established, NameChangeCooldown = 7000 };
        club.Members[22] = leader;
        return club;
    }

    private static readonly ModelClubInvite ClubInvitation = new() { ClubId = 41, Name = "Club", LeaderName = "Member", Invitee = "Second" };

    private static IEnumerable<TestCaseData> ClubAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<ClientClubPacket, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"ClubAnswer_{name}");
        yield return Case("Update", () => ClubPacket.Update(SocialClub()), p => (p.Mode, p.Club.Name, p.Club.NameChangeAvailableTime, p.Club.MemberCount), ((byte) 0, "Club", 7000L, 1));
        yield return Case("Establish", () => ClubPacket.Establish(SocialClub()), p => (p.Mode, p.ClubId, p.Name), ((byte) 1, 41L, "Club"));
        yield return Case("Create", () => ClubPacket.Create(SocialClub()), p => (p.Mode, p.Club.LeaderName), ((byte) 2, "Member"));
        yield return Case("StagedInviteResult", () => ClubPacket.StagedInviteResult(41, ClubError.s_club_err_null_user), p => (p.Mode, p.Result), ((byte) 4, 11));
        yield return Case("DeleteStagedClub", () => ClubPacket.DeleteStagedClub(41, ClubResponse.Reject), p => (p.Mode, p.Result), ((byte) 5, 76));
        yield return Case("Invited", () => ClubPacket.Invited(41, "Name"), p => (p.Mode, p.Name), ((byte) 6, "Name"));
        yield return Case("Invite", () => ClubPacket.Invite(ClubInvitation), p => (p.Mode, p.Invite.InviteeName), ((byte) 7, "Second"));
        yield return Case("AcceptInvite", () => ClubPacket.AcceptInvite(ClubInvitation), p => (p.Mode, p.Invite.InviteeName), ((byte) 8, "Second"));
        yield return Case("InviteNotification", () => ClubPacket.InviteNotification(41, "Name", true), p => (p.Mode, p.Name), ((byte) 9, "Name"));
        yield return Case("Leave", () => ClubPacket.Leave(41), p => (p.Mode, p.ClubId), ((byte) 10, 41L));
        yield return Case("StagedClubInviteReply", () => ClubPacket.StagedClubInviteReply(41, ClubResponse.Fail, "Name"), p => (p.Mode, p.Result, p.Name), ((byte) 15, 77, "Name"));
        yield return Case("Disband", () => ClubPacket.Disband(41, "Name"), p => (p.Mode, p.Name, p.Result), ((byte) 16, "Name", 207));
        yield return Case("NotifyAcceptInvite", () => ClubPacket.NotifyAcceptInvite(ClubMate(), "Name"), p => (p.Mode, p.Member.Info.Name), ((byte) 17, "Member"));
        yield return Case("LeaveNotice", () => ClubPacket.LeaveNotice(41, "Name"), p => (p.Mode, p.Name), ((byte) 18, "Name"));
        yield return Case("NotifyLogin", () => ClubPacket.NotifyLogin(41, "Name"), p => (p.Mode, p.Name), ((byte) 19, "Name"));
        yield return Case("NotifyLogout", () => ClubPacket.NotifyLogout(41, "Name", 800), p => (p.Mode, p.Time), ((byte) 20, 800L));
        yield return Case("UpdateLeader", () => ClubPacket.UpdateLeader(41, "Name", "Second"), p => (p.Mode, p.Name, p.OtherName), ((byte) 21, "Name", "Second"));
        yield return Case("ChangeBuff", () => ClubPacket.ChangeBuff(41, 5, 6), p => (p.Mode, p.BuffId, p.BuffLevel), ((byte) 22, 5, 6));
        yield return Case("UpdateMemberMap", () => ClubPacket.UpdateMemberMap(41, "Name", 2000062), p => (p.Mode, p.MapId), ((byte) 23, 2000062));
        yield return Case("UpdateMember", () => ClubPacket.UpdateMember(ClubMate()), p => (p.Mode, p.Info.Name, p.Info.Trophy), ((byte) 24, "Member", (1, 2, 3)));
        yield return Case("Rename", () => ClubPacket.Rename(41, "Name", 800), p => (p.Mode, p.Time), ((byte) 26, 800L));
        yield return Case("UpdateMemberName", () => ClubPacket.UpdateMemberName(41, "Name", "Second"), p => (p.Mode, p.Name, p.OtherName), ((byte) 27, "Name", "Second"));
        yield return Case("DeletedMember", () => ClubPacket.DeletedMember(41, "Name"), p => (p.Mode, p.Name), ((byte) 28, "Name"));
        yield return Case("Error", () => ClubPacket.Error(ClubError.s_club_err_null_user), p => (p.Mode, p.Result), ((byte) 29, 11));
        yield return Case("Join", () => ClubPacket.Join(ClubMate("Second"), "Club"), p => (p.Mode, p.ClubId), ((byte) 30, 41L));
    }

    [TestCaseSource(nameof(ClubAnswers))]
    public void ClubAnswer(Func<ByteWriter> packet, Func<ClientClubPacket, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.Club);
        ClientClubPacket read = ClientClubPacket.Read(reader, Client);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    private static IEnumerable<TestCaseData> GroupChatAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<GroupChatMessage, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"GroupChatAnswer_{name}");
        yield return Case("Load", () => {
            var chat = new ModelGroupChat(8) { Id = 8 };
            chat.Members[22] = new ModelGroupChatMember { Info = SocialPlayer() };
            chat.Members[23] = new ModelGroupChatMember { Info = SocialPlayer(23, "Second") };
            return GroupChatPacket.Load(chat);
        }, m => (((GroupChatAdd) m).Chat.Oid, ((GroupChatAdd) m).Chat.HasMemberByName("Second"), ((GroupChatAdd) m).Chat.MemberCount), (8, true, 2));
        yield return Case("Create", () => GroupChatPacket.Create(8), m => m, new GroupChatCreated(8));
        yield return Case("Invite", () => GroupChatPacket.Invite("Name", "Second", 8), m => ((GroupChatInviteSent) m).Oid, 8);
        yield return Case("Join", () => GroupChatPacket.Join("Name", "Second", 8), m => ((GroupChatInvited) m).Oid, 8);
        yield return Case("Leave", () => GroupChatPacket.Leave(8), m => m, new GroupChatRemove(8));
        yield return Case("AddMember", () => GroupChatPacket.AddMember(SocialPlayer(), "Name", 8), m => (((GroupChatMemberAdd) m).Name, ((GroupChatMemberAdd) m).Member.Name), ("Name", "Member"));
        yield return Case("RemoveMember", () => GroupChatPacket.RemoveMember("Name", 8), m => (((GroupChatMemberRemove) m).Oid, ((GroupChatMemberRemove) m).Name), (8, "Name"));
        yield return Case("MemberPicture", () => GroupChatPacket.MemberPicture(8, "Name", "picture"), m => m, new GroupChatMemberPicture(8, "Name", "picture"));
        yield return Case("LoginNotice", () => GroupChatPacket.LoginNotice("Name", 8), m => m, new GroupChatMemberOnline(8, "Name"));
        yield return Case("LogoutNotice", () => GroupChatPacket.LogoutNotice("Name", 8), m => m, new GroupChatMemberOffline(8, "Name"));
        yield return Case("Chat", () => GroupChatPacket.Chat("Name", 8, "text"), m => m, new GroupChatTalk(8, "Name", "text"));
        yield return Case("ItemLinks", () => GroupChatPacket.ItemLinks(8, "Name", [Gear()]), m => ((GroupChatItemLinks) m).Name, "Name");
        yield return Case("Error", () => GroupChatPacket.Error(GroupChatError.s_err_groupchat_maxgroup, "Name", "Second"), m => (((GroupChatResult) m).Code, ((GroupChatResult) m).Second), (10, "Second"));
    }

    [TestCaseSource(nameof(GroupChatAnswers))]
    public void GroupChatAnswer(Func<ByteWriter> packet, Func<GroupChatMessage, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.GroupChat);
        GroupChatMessage read = GroupChatMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    private static Buddy Friend(BuddyType type = BuddyType.Default) =>
        new(new BuddyEntry { Id = 51, OwnerId = 21, BuddyId = 22, LastModified = 600, Message = "hello", Type = type }, SocialPlayer());

    private static IEnumerable<TestCaseData> BuddyAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<BuddyMessage, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"BuddyAnswer_{name}");
        yield return Case("Load", () => BuddyPacket.Load([Friend()], [Friend(BuddyType.Blocked)]),
            m => (m.Entries.Count, m.Entries[0].Trophy, m.Entries[1].Blocked, m.Entries[1].Memo), (2, (1, 2, 3), true, "hello"));
        yield return Case("Invite", () => BuddyPacket.Invite("Name", "hello", BuddyError.s_buddy_err_already_buddy), m => (m.Protocol, m.Result, m.Memo), ((byte) 2, 3, "hello"));
        yield return Case("Accept", () => BuddyPacket.Accept(Friend()), m => (m.Protocol, m.Id, m.Name), ((byte) 3, 51L, "Member"));
        yield return Case("AcceptError", () => BuddyPacket.Accept(51, BuddyError.s_buddy_err_miss_id), m => (m.Protocol, m.Result, m.Id), ((byte) 3, 1, 51L));
        yield return Case("Decline", () => BuddyPacket.Decline(Friend()), m => (m.Protocol, m.Id), ((byte) 4, 51L));
        yield return Case("Block", () => BuddyPacket.Block(51, "Name", "why"), m => (m.Protocol, m.Name, m.Memo), ((byte) 5, "Name", "why"));
        yield return Case("Unblock", () => BuddyPacket.Unblock(Friend()), m => (m.Protocol, m.Id), ((byte) 6, 51L));
        yield return Case("Remove", () => BuddyPacket.Remove(Friend()), m => (m.Protocol, m.Id, m.Name), ((byte) 7, 51L, "Member"));
        yield return Case("UpdateInfo", () => BuddyPacket.UpdateInfo(Friend()), m => (m.Protocol, m.Entries[0].HomeName), ((byte) 8, "Home"));
        yield return Case("Append", () => BuddyPacket.Append(Friend(BuddyType.InRequest)), m => (m.Protocol, m.Entries[0].Received, m.Entries[0].Message), ((byte) 9, true, "hello"));
        yield return Case("UpdateBlock", () => BuddyPacket.UpdateBlock(51, "Name", "why"), m => (m.Protocol, m.Memo), ((byte) 10, "why"));
        yield return Case("NotifyAccept", () => BuddyPacket.NotifyAccept(Friend()), m => (m.Protocol, m.Id), ((byte) 11, 51L));
        yield return Case("NotifyBlock", () => BuddyPacket.NotifyBlock("Name", BuddyError.ok), m => (m.Protocol, m.Name), ((byte) 12, "Name"));
        yield return Case("Notices", () => BuddyPacket.Notices([new BuddyNotice("Name", BuddyNoticeType.Declined, 51)]), m => m.Answers[0], ("Name", "declined", 51L));
        yield return Case("NotifyOnline", () => BuddyPacket.NotifyOnline(Friend()), m => (m.Protocol, m.Id, m.Name), ((byte) 14, 51L, "Member"));
        yield return Case("StartList", BuddyPacket.StartList, m => m.Protocol, (byte) 15);
        yield return Case("Cancel", () => BuddyPacket.Cancel(Friend()), m => (m.Protocol, m.Id), ((byte) 17, 51L));
        yield return Case("Forbidden", BuddyPacket.Forbidden, m => m.Protocol, (byte) 18);
        yield return Case("EndList", () => BuddyPacket.EndList(3), m => m.Protocol, (byte) 19);
        yield return Case("AskAutoReject", BuddyPacket.AskAutoReject, m => m.Protocol, (byte) 20);
    }

    [TestCaseSource(nameof(BuddyAnswers))]
    public void BuddyAnswer(Func<ByteWriter> packet, Func<BuddyMessage, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.Buddy);
        BuddyMessage read = BuddyMessage.Read(reader);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    private static Mail Letter() {
        var mail = new Mail {
            Id = 61,
            SenderId = 23,
            ReceiverId = 22,
            Type = MailType.Player,
            SenderName = "Second",
            Title = "title",
            Content = "content",
            Meso = 700,
            ReadTime = 0,
            ExpiryTime = 9000,
            SendTime = 8000,
        };
        mail.Items.Add(Gear());
        return mail;
    }

    private static IEnumerable<TestCaseData> MailAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<MailMessage, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"MailAnswer_{name}");
        yield return Case("Load", () => MailPacket.Load([Letter(), Letter()]), m => {
            MailInfo second = ((MailMessage.Listed) m).Mails[1];
            return (second.Id, second.Sender, second.Content, second.Attachments[0].ItemId, second.Meso.Begin, second.ExpireTime, second.SentTime);
        }, (61L, "Second", "content", GearId, 700L, 9000L, 8000L));
        yield return Case("Send", () => MailPacket.Send(61), m => m is MailMessage.Sent, true);
        yield return Case("Read", () => MailPacket.Read(Letter()), m => ((MailMessage.MarkedRead) m).Id, 61L);
        yield return Case("CollectItem", () => MailPacket.CollectItem(61, 0, 800), m => (((MailMessage.Collected) m).Id, ((MailMessage.Collected) m).Time), (61L, 800L));
        yield return Case("CollectMeso", () => MailPacket.CollectMeso(61, 800), m => (((MailMessage.Collected) m).Id, ((MailMessage.Collected) m).Time), (61L, 800L));
        yield return Case("CollectRead", () => MailPacket.CollectRead(Letter()), m => ((MailMessage.CollectedAll) m).Id, 61L);
        yield return Case("AdBill", () => MailPacket.AdBill(Letter()), m => m is MailMessage.AdBought, true);
        yield return Case("Deleted", () => MailPacket.Deleted(61), m => ((MailMessage.Deleted) m).Id, 61L);
        yield return Case("Notify", () => MailPacket.Notify(3, true, 2), m => (((MailMessage.New) m).Unread, ((MailMessage.New) m).Alarm, ((MailMessage.New) m).UnreadAlarm), (3, true, 2));
        yield return Case("NotifyTemporary", MailPacket.NotifyTemporary, m => m is MailMessage.Full, true);
        yield return Case("StartList", MailPacket.StartList, m => m is MailMessage.Clear, true);
        yield return Case("EndList", MailPacket.EndList, m => m is MailMessage.EndList, true);
        yield return Case("Error", () => MailPacket.Error(MailError.s_mail_error_alreadyread), m => ((MailMessage.Error) m).Code + ((MailMessage.Error) m).Type, 16);
        yield return Case("Gift", () => MailPacket.Gift("Second", GearId, 4, 2, "", ""), m => (((MailMessage.Gift) m).ItemId, ((MailMessage.Gift) m).Count), (GearId, 2));
    }

    [TestCaseSource(nameof(MailAnswers))]
    public void MailAnswer(Func<ByteWriter> packet, Func<MailMessage, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.Mail);
        MailMessage read = MailMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    private static Mail SystemMail(string content, long meso = 0, bool item = false, params (string, string)[] args) {
        var mail = new Mail { Id = 62, ReceiverId = 22, Type = MailType.System, Content = content, ContentArgs = args.ToList(), Meso = meso };
        if (item) {
            mail.Items.Add(Gear());
        }
        return mail;
    }

    // A system mail whose id the global client's table has goes out with the id; one it has not, with a sender, title and text.
    [TestCase("50000000", false, 0, "", "", "50000000")]
    [TestCase("53000092", false, 0, "", "", "53000092")]
    [TestCase("own text", false, 0, "", "", "own text")]
    [TestCase("200926008", true, 0, "MapleStory 2 Team", "An item has arrived!", "It is attached to this mail. You need a free slot in your bag to take it.")]
    [TestCase("53000093", false, 5, "MapleStory 2 Team", "A payment has arrived!", "It is attached to this mail and is lost when the mail runs out.")]
    [TestCase("", true, 0, "MapleStory 2 Team", "An item has arrived!", "It is attached to this mail. You need a free slot in your bag to take it.")]
    [TestCase("40000007", false, 0, "MapleStory 2 Team", "Divorce cancelled", "{0} has cancelled the divorce. You are still married.")]
    public void SystemMail_HasATextTheClientCanShow(string content, bool item, long meso, string sender, string title, string text) {
        ByteReader reader = Wire(MailPacket.Load([SystemMail(content, meso, item, ("str", "Second"))]), Inbound.Mail);
        MailInfo read = ((MailMessage.Listed) MailMessage.Read(reader, Client)).Mails[0];
        AtEnd(reader);
        Assert.That((read.Sender, read.Title, read.Content), Is.EqualTo((sender, title, text)));
        Assert.That(read.ContentArgs, Does.Contain("Second"));
    }

    [Test]
    public void SystemMail_RowsAndWeddingTexts() {
        Assert.That(new[] { 18051001, 19101804, 50000009, 190919004 }.All(GlobalMailText.HasRow)); // rows of systemmailcontentna.xml
        Assert.That(new[] { 0, 19101807, 50000011, 160331001, 180524005 }.Any(GlobalMailText.HasRow), Is.False);
        foreach (int id in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 13 }.Select(kind => 40000000 + kind)) {
            Assert.That(GlobalMailText.Of(SystemMail(id.ToString())).Title, Is.Not.EqualTo("A message for you"), $"{id}");
        }
    }

    // The mentor's reward mail names texts by key, and the global client's stringcommon.xml lacks these three.
    [Test]
    public void MentorRewardMail_HasATextTheClientCanShow() {
        var mail = new Mail {
            Id = 62,
            ReceiverId = 22,
            Type = MailType.System,
            TitleArgs = [("str", "Second")],
            ContentArgs = [("str", "Second"), ("str", "500")],
        };
        mail.SetSenderName(StringCode.s_mentoring_new_mentor_mail_sender);
        mail.SetTitle(StringCode.s_mentoring_new_mentor_mail_title);
        mail.SetContent(StringCode.s_mentoring_new_mentor_mail_content);

        ByteReader reader = Wire(MailPacket.Load([mail]), Inbound.Mail);
        MailInfo read = ((MailMessage.Listed) MailMessage.Read(reader, Client)).Mails[0];
        AtEnd(reader);
        Assert.That(read.Sender + read.Title + read.Content, Does.Not.Contain("s_mentoring"));
        Assert.That((read.Sender, read.Title.Contains("{0}"), read.Content.Contains("{0}") && read.Content.Contains("{1}")),
            Is.EqualTo(("MapleStory 2 Team", true, true)));
    }

    // Only the server's own mail is given a text: a player may write the name of the key.
    [Test]
    public void APlayersMail_KeepsItsText() {
        var mail = new Mail { Id = 63, ReceiverId = 22, Type = MailType.Player, SenderName = "Second", Title = "keys", Content = "s_mentoring_new_mentor_mail_content" };
        Assert.That(GlobalMailText.Of(mail), Is.EqualTo(("Second", "keys", "s_mentoring_new_mentor_mail_content")));
    }

    // A mail that is only its text is not sent when the global client has none.
    [Test]
    public void EventMail_OnlyWithAText() {
        static GameEventMetadata Row(GameEventType type, GameEventData data) =>
            new(1, type, DateTime.MinValue, DateTime.MaxValue, TimeSpan.Zero, TimeSpan.Zero, [], data, "", "", "", "");
        GameEventMetadata[] running = [
            Row(GameEventType.CharacterFirstConnect, new CharacterFirstConnectMail(160331001)),
            Row(GameEventType.CharacterFirstConnect, new CharacterFirstConnectMail(190207001)),
            Row(GameEventType.SendMail, new SendMailEvent("ReturnUser", 170531002, MailType.Notice, 90)),
            Row(GameEventType.SendMail, new SendMailEvent("ReturnUser", 190919001, MailType.Notice, 90)),
        ];
        Assert.That(EventMailRules.FirstConnect(running, 22).Select(mail => mail.Content), Is.EqualTo(new[] { "190207001" }));
        Assert.That(EventMailRules.ReturnUser(running, 22, 1, 91 * 86400).Select(mail => mail.Content), Is.EqualTo(new[] { "190919001" }));
    }

    private static IEnumerable<TestCaseData> MentorAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<MentoringPacket, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"MentorAnswer_{name}");
        var entry = new MentorPacket.Entry(71, SocialPlayer());
        yield return Case("UpdateRole", () => MentorPacket.UpdateRole(MentorRole.Mentor, 4), p => (p.Mode, p.Result, p.Value), ((byte) 1, (byte) MentorRole.Mentor, 4));
        yield return Case("MenteeInvitations", () => MentorPacket.MenteeInvitations(entry, entry), p => (p.Mode, p.Entries.Count, p.Entries[1].Y), ((byte) 2, 2, (int) Job.Knight));
        yield return Case("MyList", () => MentorPacket.MyList(entry), p => (p.Mode, p.Entries[0].Name, p.Entries[0].C), ((byte) 3, "Member", 22L));
        yield return Case("AssignReturningUser", MentorPacket.AssignReturningUser, p => p.Mode, (byte) 4);
        yield return Case("MenteeInvite", () => MentorPacket.MenteeInvite(22, "Name"), p => (p.Mode, p.Id, p.Name), ((byte) 5, 22L, "Name"));
        yield return Case("AcceptMentorInvite", () => MentorPacket.AcceptMentorInvite(71), p => (p.Mode, p.Id), ((byte) 6, 71L));
        yield return Case("DeclineMentorInvite", () => MentorPacket.DeclineMentorInvite(71), p => (p.Mode, p.Id), ((byte) 7, 71L));
        yield return Case("AssignMentor", MentorPacket.AssignMentor, p => p.Mode, (byte) 8);
        yield return Case("Load", MentorPacket.Load, p => p.Mode, (byte) 9);
        yield return Case("AttendDate", () => MentorPacket.AttendDate(3, 800), p => (p.Mode, p.Value, p.Id), ((byte) 10, 3, 800L));
        yield return Case("DailyPoints", () => MentorPacket.DailyPoints(5, 800), p => (p.Mode, p.ValueB, p.Id), ((byte) 11, 5, 800L));
        yield return Case("AccountCharacters", () => MentorPacket.AccountCharacters(22, 23), p => (p.Mode, p.Id, p.IdB), ((byte) 12, 22L, 23L));
        yield return Case("ReceiveMenteeInvite", () => MentorPacket.ReceiveMenteeInvite(entry), p => (p.Mode, p.Name, p.Entries[0].A), ((byte) 14, "Member", 71L));
        yield return Case("PairOnline", () => MentorPacket.PairOnline((22, true), (23, false)), p => (p.Mode, p.PairModes[1]), ((byte) 15, new MentorPairMode(23, false)));
        yield return Case("Error", () => MentorPacket.Error((MentorError) 2), p => (p.Mode, p.Result), ((byte) 16, (byte) 2));
    }

    [TestCaseSource(nameof(MentorAnswers))]
    public void MentorAnswer(Func<ByteWriter> packet, Func<MentoringPacket, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.Mentoring);
        MentoringPacket read = MentoringPacket.Read(reader);
        // The role is the only mode the reader leaves to the dialog.
        if (read.Mode != 0) AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    private static WeddingHall Hall() => new() {
        Id = 81,
        MarriageId = 80,
        ReserverAccountId = 11,
        ReserverCharacterId = 22,
        ReserverName = "Member",
        PartnerName = "Second",
        CeremonyTime = 7000,
        PackageId = 2,
        PackageHallId = 3,
        Public = true,
        GuestList = { [23] = 12 },
    };

    private static Marriage Couple() => new() {
        Id = 80,
        Status = MaritalStatus.Married,
        Partner1 = new MarriagePartner { Info = SocialPlayer(23, "Second"), Message = "one", Profile = "a" },
        Partner2 = new MarriagePartner { Info = SocialPlayer(), Message = "two", Profile = "b" },
        Exp = 90,
        CreationTime = 500,
        MarriageTime = 600,
        ExpHistory = [new MarriageExp { Type = MarriageExpType.None, Amount = 5, Time = 700 }],
    };

    private static IEnumerable<TestCaseData> WeddingAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<ClientWeddingPacket, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"WeddingAnswer_{name}");
        yield return Case("UpdateMarriage", () => WeddingPacket.UpdateMarriage(Couple()),
            p => (p.Mode, p.Proxy.Groom.Name, p.Proxy.Bride.CharacterId, p.Proxy.Meso, p.Proxy.Log[0].Time), ((byte) 0, "Second", 22L, 90L, 700L));
        yield return Case("UpdateHall", () => WeddingPacket.UpdateHall(Hall()), p => (p.Mode, p.Ticket.HallSn, p.Invited[0]), ((byte) 1, 81L, new KeyValuePair<long, long>(12, 23)));
        yield return Case("Error", () => WeddingPacket.Error(WeddingError.s_wedding_result_decline_propose), p => p.Mode, (byte) 2);
        yield return Case("Proposal", () => WeddingPacket.Proposal("Name", 22), p => (p.Mode, p.Id, p.Name), ((byte) 3, 22L, "Name"));
        yield return Case("Engaged", () => WeddingPacket.Engaged(Couple()), p => (p.Mode, p.Proxy.MessageA1), ((byte) 6, "b"));
        yield return Case("DivorceRequest", WeddingPacket.DivorceRequest, p => p.Mode, (byte) 8);
        yield return Case("Reserve", () => WeddingPacket.Reserve(Hall()), p => (p.Mode, p.Ticket.Bride), ((byte) 13, "Second"));
        yield return Case("ConfirmReservation", () => WeddingPacket.ConfirmReservation(Hall()), p => (p.Mode, p.Ticket.Time), ((byte) 15, 7000L));
        yield return Case("RequestCancelReservation", WeddingPacket.RequestCancelReservation, p => p.Mode, (byte) 16);
        yield return Case("NoRefundCancelOffer", () => WeddingPacket.NoRefundCancelOffer(WeddingError.s_wedding_result_decline_propose), p => (p.Mode, p.Reason), ((byte) 17, (ushort) 2));
        yield return Case("AcceptCancelReservation", WeddingPacket.AcceptCancelReservation, p => p.Mode, (byte) 19);
        yield return Case("ReservationChangeRequest", () => WeddingPacket.ReservationChangeRequest(Hall(), 400), p => (p.Mode, p.Cost), ((byte) 20, 400L));
        yield return Case("ReservationChanged", () => WeddingPacket.ReservationChanged(Hall(), 400), p => (p.Mode, p.Cost), ((byte) 22, 400L));
        yield return Case("InvitationClear", WeddingPacket.InvitationClear, p => p.Mode, (byte) 23);
        yield return Case("Ticket", () => WeddingPacket.Ticket(8001, Hall()), p => (p.Mode, p.Id, p.Ticket.HallId), ((byte) 24, 8001L, 3));
        yield return Case("InvitationRemove", () => WeddingPacket.InvitationRemove(8001), p => (p.Mode, p.Id), ((byte) 25, 8001L));
        yield return Case("InvitationFound", () => WeddingPacket.InvitationFound(12, 23, "Second"), p => (p.FoundAccountId, p.FoundCharacterId, p.Name), (12L, 23L, "Second"));
        yield return Case("InvitationOk", WeddingPacket.InvitationOk, p => p.Mode, (byte) 29);
        yield return Case("MutualAgree", () => WeddingPacket.MutualAgree(WeddingAgreeType.PartnerName, "Name"), p => (p.Mode, p.Result, p.Name), ((byte) 30, (byte) 3, "Name"));
        yield return Case("MutualCancel", () => WeddingPacket.MutualCancel(WeddingAgreeType.EndActing), p => (p.Mode, p.Result), ((byte) 31, (byte) 2));
        yield return Case("OwnProfile", WeddingPacket.OwnProfile, p => p.Mode, (byte) 35);
        yield return Case("Emotion", () => WeddingPacket.Emotion(9), p => (p.Mode, p.EmotionId), ((byte) 39, 9));
    }

    [TestCaseSource(nameof(WeddingAnswers))]
    public void WeddingAnswer(Func<ByteWriter> packet, Func<ClientWeddingPacket, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.Wedding);
        ClientWeddingPacket read = ClientWeddingPacket.Read(reader);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    [Test]
    public void AccountBlocks() {
        ClientBlockPacket Read(ByteWriter packet) {
            ByteReader reader = Wire(packet, Inbound.AdminBlock);
            ClientBlockPacket read = ClientBlockPacket.Read(reader);
            AtEnd(reader);
            return read;
        }

        var block = new ModelAccountBlock { Id = 91, AccountId = 11, Kind = 2, Reason = "reason", StartTime = 100, ExpiryTime = 200 };
        Assert.Multiple(() => {
            Ms2.Net.Packets.AccountBlock record = ((ClientBlockPacket.Blocks) Read(Maple2.Server.Game.Packets.AdminBlockPacket.Load([block, block]))).Records[1];
            Assert.That((record.Id, record.Kind, record.Reason, record.Start, record.Expiry), Is.EqualTo((91L, 2, "reason", 100L, 200L)));
            Assert.That(Read(Maple2.Server.Game.Packets.AdminBlockPacket.Remove(91)), Is.EqualTo(new ClientBlockPacket.Removed(91)));
            Assert.That(Read(Maple2.Server.Game.Packets.AdminBlockPacket.SetExpiry(91, 2, 300, 100)), Is.EqualTo(new ClientBlockPacket.Expiry(91, 2, 300, 100)));
        });
    }
}
