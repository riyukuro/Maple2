using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Packets;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ModelMember = Maple2.Model.Game.GuildMember;
using ServerGuildSearchEntry = Maple2.Model.Game.GuildSearchEntry;

namespace Maple2.Server.Tests.Global;

// The guild packets. The client's reader gives every answer its Korean number (Type), so a wrong number shows at once.
public partial class ClientReaderTests {
    private static PlayerInfo SocialPlayer(long characterId = 22, string name = "Member") =>
        new(new CharacterInfo(11, characterId, name, "motto", "picture", Gender.Female, Job.Knight, 45), "Home", new AchievementInfo { Combat = 1, Adventure = 2, Lifestyle = 3 }, []) {
            MapId = 2000062,
            Channel = 1,
            GearScore = 1234,
        };

    private static ModelMember SocialMember() => new() {
        Info = SocialPlayer(),
        GuildId = 7,
        Message = "memo",
        Rank = 2,
        JoinTime = 1000,
        CheckinTime = 2000,
        DonationTime = 3000,
        WeeklyContribution = 40,
        TotalContribution = 50,
        DailyDonationCount = 6,
    };

    private static Guild SocialGuild() {
        var guild = new Guild(7, "Guild", 11, 22, "Member") {
            Emblem = "emblem.dds",
            Notice = "notice",
            CreationTime = 900,
            Experience = 1200,
            Funds = 3400,
            HouseRank = 2,
            HouseTheme = 3,
            Listed = true,
            Focus = GuildFocus.Social,
            Capacity = 70,
        };
        guild.Members[22] = SocialMember();
        guild.Ranks.Add(new GuildRank { Id = 0, Name = "Master", Permission = GuildPermission.All });
        guild.Ranks.Add(new GuildRank { Id = 1, Name = "Jr", Permission = GuildPermission.Default });
        guild.Buffs.Add(new GuildBuff(10001, 3, 4000));
        guild.Events.Add(new GuildEvent(2, 1));
        guild.Posters.Add(new GuildPoster { Id = 5, Picture = "poster", OwnerId = 22, OwnerName = "Member", ResourceId = 6 });
        guild.Npcs.Add(new GuildNpc(GuildNpcType.Equip, 4));
        guild.Storage.Add(new RewardItem(GearId, 4, 2));
        return guild;
    }

    // Read with the client's guild reader, which ends in the season block of the global client alone.
    [Test]
    public void GuildRecord() {
        ByteReader reader = Wire(GuildPacket.Load(SocialGuild()), Inbound.Guild);
        GuildInfo read = GuildMessage.Read(reader, Client).Info;
        AtEnd(reader);
        Assert.Multiple(() => {
            Assert.That((read.Id, read.Name, read.Code, read.MaxMembers, read.Notice), Is.EqualTo((7L, "Guild", "emblem.dds", 70, "notice")));
            Assert.That((read.MasterFirstId, read.MasterCharId, read.MasterName, read.CreateTime), Is.EqualTo((11L, 22L, "Member", 900L)));
            Assert.That((read.Exp, read.Fund, read.HouseLevel, read.HouseTheme), Is.EqualTo((1200, 3400, 2, 3)));
            Assert.That((read.Members.Count, read.Grades.Count, read.Skills.Count, read.CustomEvents.Count), Is.EqualTo((1, 2, 1, 1)));
            Assert.That((read.Records.Count, read.Npcs.Count, read.StorageItems.Count), Is.EqualTo((1, 1, 1)));
        });
    }

    private static IEnumerable<TestCaseData> GuildAnswers() {
        PlayerInfo player = SocialPlayer();
        ModelMember member = SocialMember();
        var invite = new GuildInvite { GuildId = 7, GuildName = "Guild", SenderName = "Sender", ReceiverName = "Receiver" };
        var rank = new GuildRank { Id = 2, Name = "Rank", Permission = GuildPermission.Default };
        var buff = new GuildBuff(10001, 3, 4000);
        (int Type, ByteWriter Packet)[] all = [
            (0x01, GuildPacket.Created("Guild")), (0x02, GuildPacket.Disbanded()), (0x03, GuildPacket.Invited("Name")),
            (0x04, GuildPacket.InviteInfo(invite)), (0x05, GuildPacket.InviteReply(invite, true)),
            (0x06, GuildPacket.NotifyInvite("Name", GuildInvite.Response.RejectInvite)), (0x07, GuildPacket.Leave()),
            (0x08, GuildPacket.Expelled("Name")), (0x09, GuildPacket.NotifyExpel("Name")), (0x0a, GuildPacket.UpdateMemberRank("Name", 2)),
            (0x0c, GuildPacket.UpdateMemberName("Old", "New")), (0x0e, GuildPacket.UpdateMemberGearScore("Name", 9)), (0x0f, GuildPacket.CheckedIn()),
            (0x12, GuildPacket.Joined("Name", member)), (0x13, GuildPacket.NotifyLeave("Name")), (0x14, GuildPacket.NotifyExpelMember("Name", "Other")),
            (0x15, GuildPacket.NotifyUpdateMemberRank("Name", "Other", 2)), (0x16, GuildPacket.NotifyUpdateMemberMessage(member)),
            (0x17, GuildPacket.NotifyLogin("Name")), (0x18, GuildPacket.NotifyLogout("Name", 5)), (0x19, GuildPacket.NotifyUpdateLeader("Old", "New")),
            (0x1a, GuildPacket.NotifyUpdateNotice("Name", 1, "Text")), (0x1b, GuildPacket.NotifyUpdateEmblem("Name", "emblem.dds")),
            (0x1c, GuildPacket.NotifyUpdateCapacity("Name", 70)), (0x1d, GuildPacket.NotifyUpdateRank(new InterfaceText("Text", false), rank)),
            (0x1e, GuildPacket.NotifyUpdateFocus("Name", true, GuildFocus.Social)), (0x1f, GuildPacket.UpdateMemberMap("Name", 2000062)),
            (0x20, GuildPacket.UpdateMember(player)), (0x22, GuildPacket.UpdateName("Guild")), (0x23, GuildPacket.Achievement("Name", 1, 2, true)),
            (0x24, GuildPacket.CheckInTime("Name", 5)), (0x25, GuildPacket.MemberRaid("Name", 1, 2)), (0x26, GuildPacket.PvpMemberCounts([member])),
            (0x27, GuildPacket.PvpState(default)), (0x28, GuildPacket.PvpMatched(true)), (0x29, GuildPacket.PvpRating(1, 2, 3)),
            (0x2a, GuildPacket.PvpResult(true, "Other")), (0x2b, GuildPacket.PvpRegistered("Name")), (0x2c, GuildPacket.PvpUnregistered("Name")),
            (0x2e, GuildPacket.WithdrawApplication(5)), (0x2f, GuildPacket.NotifyApplication("Name", "Other", 5, true)), (0x30, GuildPacket.NotifyApplicant("Guild", 5, true)),
            (0x32, GuildPacket.GuildExperience(5)), (0x33, GuildPacket.GuildFunds(5)), (0x35, GuildPacket.GuildContribution(member, 5)),
            (0x36, GuildPacket.NotifyUseBuff("Name", buff)), (0x37, GuildPacket.UpgradeBuff("Name", buff)), (0x38, GuildPacket.NotifyOpenEvent("Name", new GuildEvent(1, 2))),
            (0x39, GuildPacket.UpgradeHouse("Name", 2, 3)), (0x3a, GuildPacket.UpdatePoster(new GuildPoster { Id = 5, Picture = "poster", OwnerId = 22, OwnerName = "Name", ResourceId = 6 })),
            (0x3b, GuildPacket.UpgradeNpc("Name", new GuildNpc(GuildNpcType.Equip, 4))), (0x3d, GuildPacket.WeeklyContributionReset()),
            (0x3f, GuildPacket.UpdateLeader("Name")), (0x40, GuildPacket.UpdateNotice("Text")), (0x41, GuildPacket.UpdateEmblem("emblem.dds")),
            (0x42, GuildPacket.UpdateCapacity(70)), (0x43, GuildPacket.UpdateRank(rank)), (0x44, GuildPacket.UpdateFocus(true, GuildFocus.Social)),
            (0x47, GuildPacket.SendMail()), (0x4a, GuildPacket.PvpHistory([new GuildPvpMatch()])), (0x4b, GuildPacket.PvpSeason([new GuildPvpSeason()])),
            (0x4c, GuildPacket.ExpelledOffline([new GuildExpelNotice("Name", 5)])), (0x4d, GuildPacket.AddTag("Name", "Guild")), (0x4e, GuildPacket.RemoveTag("Name")),
            (0x4f, GuildPacket.Error(GuildError.s_guild_err_unknown)), (0x52, GuildPacket.SendApplication(5, "Guild")), (0x53, GuildPacket.CancelApplication(5, "Guild")),
            (0x54, GuildPacket.RespondApplication(5, "Name", true)), (0x5a, GuildPacket.UseBuff(10001)), (0x5b, GuildPacket.UsePersonalBuff(1)),
            (0x61, GuildPacket.AddContribution(1, 2)), (0x63, GuildPacket.OpenEvent(1)), (0x6d, GuildPacket.StorageGift(GuildError.none, "Name")),
            (0x6e, GuildPacket.StorageItem(new RewardItem(GearId, 4, 2))), (0x70, GuildPacket.StorageHistory([new GuildStorageLog(1, 2, "Giver", 3, 4, "Taker", GearId, 4, 2, 5)])),
            (0x71, GuildPacket.Donated(member)), (0x75, GuildPacket.VsGameMatchCanceled()), (0x76, GuildPacket.VsGameTicket(true, false)),
            (0x77, GuildPacket.VsGameOpen(1)), (0x7a, GuildPacket.VsGameResult([(7, "Guild", "emblem.dds", 3)])), (0x7b, GuildPacket.VsGameReward(1, 2)),
        ];
        return all.Select(entry => new TestCaseData(entry.Type, entry.Packet).SetArgDisplayNames($"0x{entry.Type:x2}"));
    }

    [TestCaseSource(nameof(GuildAnswers))]
    public void GuildAnswer(int type, ByteWriter packet) {
        ByteReader reader = Wire(packet, Inbound.Guild);
        GuildMessage read = GuildMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That(read.Type, Is.EqualTo(type));
    }

    [Test]
    public void GuildAnswerValues() {
        GuildMessage Read(ByteWriter packet) => GuildMessage.Read(Wire(packet, Inbound.Guild), Client);
        Assert.Multiple(() => {
            Assert.That(Read(GuildPacket.GuildFunds(3400)).Value, Is.EqualTo(3400));
            Assert.That(Read(GuildPacket.UpgradeBuff("Name", new GuildBuff(10001, 3, 4000))).Skill, Is.EqualTo(new GuildSkillState(10001, 3, 4000)));
            Assert.That(Read(GuildPacket.UpgradeHouse("Name", 2, 3)), Has.Property(nameof(GuildMessage.HouseLevel)).EqualTo(2).And.Property(nameof(GuildMessage.HouseTheme)).EqualTo(3));
            Assert.That(Read(GuildPacket.Donated(SocialMember())), Has.Property(nameof(GuildMessage.DonationCount)).EqualTo(6).And.Property(nameof(GuildMessage.DonationTime)).EqualTo(3000));
        });
    }

    // The guild lists: the field order is the Korean client's (14030c0b0, 14030c690, 14030cee0), the number alone differs.
    // The reader's own global forms of the four have another order, so its Korean ones are used behind the number.
    [Test]
    public void GuildLists() {
        Guild guild = SocialGuild();
        var application = new GuildApplication { Id = 5, Guild = guild, Applicant = SocialPlayer(name: "Applicant"), CreationTime = 600 };
        var entry = new ServerGuildSearchEntry(7, "Guild", "emblem.dds", 3, 1200, 11, 22, "Member");

        ByteReader reader = List(GuildPacket.ReceiveApplication(application), 0x2d, false);
        IsApplication(GuildJoinRequestForGuild.Read(reader));
        AtEnd(reader);
        reader = List(GuildPacket.ListApplications([application]), 0x53);
        IsApplication(GuildJoinRequestForGuild.Read(reader));
        AtEnd(reader);
        reader = List(GuildPacket.ListAppliedGuilds([(application, 3)]), 0x54);
        GuildJoinRequest applied = GuildJoinRequest.Read(reader);
        AtEnd(reader);
        Assert.That((applied.Id, applied.GuildId, applied.GuildName, applied.Exp, applied.Mark, applied.MemberCount, applied.Capacity, applied.MasterName),
            Is.EqualTo((5L, 7L, "Guild", 1200, "emblem.dds", 3, 70, "Member")));
        reader = List(GuildPacket.ListGuilds([(entry, 70)]), 0x55);
        Ms2.Net.Packets.GuildSearchEntry found = Ms2.Net.Packets.GuildSearchEntry.Read(reader);
        AtEnd(reader);
        Assert.That((found.GuildId, found.Name, found.Exp, found.Mark, found.MemberCount, found.Capacity, found.MasterName),
            Is.EqualTo((7L, "Guild", 1200, "emblem.dds", 3, 70, "Member")));
        return;

        static ByteReader List(ByteWriter packet, byte mode, bool counted = true) {
            ByteReader reader = Wire(packet, Inbound.Guild);
            Assert.That(reader.ReadByte(), Is.EqualTo(mode));
            if (counted) {
                Assert.That((reader.ReadInt(), reader.ReadByte()), Is.EqualTo((1, (byte) 1)));
            }
            return reader;
        }

        static void IsApplication(GuildJoinRequestForGuild read) =>
            Assert.That((read.Id, read.GuildId, read.AccountId, read.CharId, read.Name, read.Level, read.Time), Is.EqualTo((5L, 7L, 11L, 22L, "Applicant", 45, 600L)));
    }
}
