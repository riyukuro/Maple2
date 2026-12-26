using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;

namespace Maple2.Server.Tests.Global;

// Chat lines, stickers, the world megaphone, couple emotes, the couple's badge, the wedding list and the premium club: every
// answer the server builds, read by the client's reader to its last byte.
public partial class ClientReaderTests {
    private static IEnumerable<TestCaseData> ChatLines() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<ChatMessage, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"ChatLine_{name}");
        foreach (ChatType type in new[] { ChatType.Normal, ChatType.Party, ChatType.Guild, ChatType.World, ChatType.Channel }) {
            yield return Case(type.ToString(), () => ChatPacket.Message(21, 22, "Member", type, "text", gm: true, channel: 3),
                m => (m.AccountId, m.CharacterId, m.Name, m.Text, m.Type, m.Gm), (21L, 22L, "Member", "text", (int) type, true));
        }
        yield return Case("Super", () => ChatPacket.Message(21, 22, "Member", ChatType.Super, "text", superChatId: 20300078), m => (m.Type, m.ItemId), ((int) ChatType.Super, 20300078));
        yield return Case("Club", () => ChatPacket.Message(21, 22, "Member", ChatType.Club, "text", clubId: 41), m => (m.Type, m.ClubId), ((int) ChatType.Club, 41L));
        yield return Case("WhisperTo", () => ChatPacket.Whisper(21, 22, "Second", "text"), m => (m.Type, m.Name, m.Text), ((int) ChatType.WhisperTo, "Second", "text"));
        yield return Case("WhisperFrom", () => ChatPacket.Whisper(21, 22, "Member", "text", "picture"), m => (m.Type, m.Text, m.WhisperWindow), ((int) ChatType.WhisperFrom, "text", "picture"));
        yield return Case("WhisperReject", () => ChatPacket.WhisperReject(21, 22, "Second", 1), m => (m.Type, m.Name), ((int) ChatType.WhisperReject, "Second"));
        yield return Case("System", () => ChatPacket.System("Type", "text"), m => (m.Type, m.Text), ((int) ChatType.System, "text"));
        yield return Case("AlertCode", () => ChatPacket.Alert(StringCode.s_err_lack_meso), m => (m.Type, m.Common, m.CommonId),
            ((int) ChatType.NoticeAlert, true, StringCodeMap.ToClient(StringCode.s_err_lack_meso)));
        yield return Case("AlertText", () => ChatPacket.Alert("text"), m => (m.Type, m.Text), ((int) ChatType.NoticeAlert, "text"));
    }

    [TestCaseSource(nameof(ChatLines))]
    public void ChatLine(Func<ByteWriter> packet, Func<ChatMessage, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.UserChat);
        ChatMessage read = ChatMessage.Read(reader);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    [Test]
    public void ChatLine_Wedding() {
        ByteReader reader = Wire(ChatPacket.Wedding(21, 22, "Member", "text", 20300078, 81, 1, 2, 3000, "Member", "Second"), Inbound.UserChat);

        ChatMessage line = ChatMessage.Read(reader);
        Assert.That((line.Type, line.ItemId), Is.EqualTo(((int) ChatType.Wedding, 20300078)));
        Assert.That(WeddingChatHall.Read(reader), Is.EqualTo(new WeddingChatHall(81, 1, 2, 3000, "Member", "Second")));
        AtEnd(reader);
    }

    private static IEnumerable<TestCaseData> ChatStickerAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<ChatStampMessage, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"ChatStickerAnswer_{name}");
        yield return Case("Load", () => ChatStickerPacket.Load([30, 31], [new ChatSticker(3, 5000), new ChatSticker(4, 6000)]), m => {
            var list = (ChatStampMessage.List) m;
            return (list.Favorites.Count, list.Favorites[1], list.Groups.Count, list.Groups[1].Id, list.Groups[1].Expire);
        }, (2, 31u, 2, 4u, 6000L));
        yield return Case("ExpiredNotify", () => ChatStickerPacket.ExpiredNotify([3], [30, 31]),
            m => (((ChatStampMessage.Expired) m).Groups.Single(), ((ChatStampMessage.Expired) m).Favorites[1]), (3u, 31u));
        yield return Case("Add", () => ChatStickerPacket.Add(Gear(), new ChatSticker(3, 5000)),
            m => (((ChatStampMessage.Added) m).ItemId, ((ChatStampMessage.Added) m).Groups.Single()), (GearId, new ChatEmoticonGroup(3, 5000)));
        yield return Case("Use", () => ChatStickerPacket.Use(30, "window", 8), m => m, new ChatStampMessage.Typed(30, "window", 8));
        yield return Case("GroupChat", () => ChatStickerPacket.GroupChat(30, "window"), m => m, new ChatStampMessage.GroupSent(30, "window"));
        yield return Case("Favorite", () => ChatStickerPacket.Favorite(30), m => m, new ChatStampMessage.MovedToEnd(30));
        yield return Case("Unfavorite", () => ChatStickerPacket.Unfavorite(30), m => m, new ChatStampMessage.Removed(30));
        yield return Case("Error", () => ChatStickerPacket.Error(ChatStickerError.s_msg_chat_emoticon_add_failed_already_exist), m => m, new ChatStampMessage.Result(2));
    }

    [TestCaseSource(nameof(ChatStickerAnswers))]
    public void ChatStickerAnswer(Func<ByteWriter> packet, Func<ChatStampMessage, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.ChatStamp);
        ChatStampMessage read = ChatStampMessage.Read(reader);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }

    [Test]
    public void SuperWorldChatAnswers() {
        ByteReader select = Wire(SuperChatPacket.Select(7, 20300078), Inbound.SuperWorldChat);
        Assert.That(SuperWorldChatMessage.Read(select), Is.EqualTo(new SuperWorldChatMessage.Select(7, 20300078)));
        AtEnd(select);

        ByteReader deselect = Wire(SuperChatPacket.Deselect(7), Inbound.SuperWorldChat);
        Assert.That(SuperWorldChatMessage.Read(deselect), Is.EqualTo(new SuperWorldChatMessage.Deselect(7)));
        AtEnd(deselect);
    }

    private static IEnumerable<TestCaseData> BuddyEmoteAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, BuddyEmoteMessage expected) =>
            new TestCaseData(packet, expected).SetName($"BuddyEmoteAnswer_{name}");
        yield return Case("InviteConfirm", () => BuddyEmotePacket.InviteConfirm(23), new BuddyEmoteMessage.InviteSent(23));
        yield return Case("Error", () => BuddyEmotePacket.Error(BuddyEmoteError.s_couple_emotion_failed_requset_auto_decline), new BuddyEmoteMessage.Failed(3));
        yield return Case("Accept", () => BuddyEmotePacket.Accept(90200001, 23), new BuddyEmoteMessage.Accepted(90200001, 23));
        yield return Case("Decline", () => BuddyEmotePacket.Decline(90200001, 23), new BuddyEmoteMessage.Declined(90200001, 23));
        yield return Case("Start", () => BuddyEmotePacket.Start(90200001, 22, 23, new Vector3(1, 2, 3), new Vector3(4, 5, 6), 99),
            new BuddyEmoteMessage.Start(90200001, 22, 23, new Vector3(1, 2, 3), new Vector3(4, 5, 6), 99));
        yield return Case("Cancel", () => BuddyEmotePacket.Cancel(90200001, 23), new BuddyEmoteMessage.Left(90200001, 23));
    }

    [TestCaseSource(nameof(BuddyEmoteAnswers))]
    public void BuddyEmoteAnswer(Func<ByteWriter> packet, BuddyEmoteMessage expected) {
        ByteReader reader = Wire(packet(), Inbound.BuddyEmote);
        Assert.That(BuddyEmoteMessage.Read(reader), Is.EqualTo(expected));
        AtEnd(reader);
    }

    [Test]
    public void BuddyEmoteAnswer_Invite() {
        var test = new TestGameSession();
        Player player = test.Start().Player.Value;

        ByteReader reader = Wire(BuddyEmotePacket.Invite(90200001, player), Inbound.BuddyEmote);
        Assert.That(BuddyEmoteMessage.Read(reader), Is.EqualTo(new BuddyEmoteMessage.Invite(90200001, player.Character.Id, player.Character.Name)));
        AtEnd(reader);
    }

    private static IEnumerable<TestCaseData> BuddyBadgeAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, BuddyBadgeMessage expected) =>
            new TestCaseData(packet, expected).SetName($"BuddyBadgeAnswer_{name}");
        yield return Case("Start", () => BuddyBadgePacket.Start(22), new BuddyBadgeMessage(0, 22, 0, null!));
        yield return Case("Stop", () => BuddyBadgePacket.Stop(22), new BuddyBadgeMessage(1, 22, 0, null!));
        yield return Case("ShowToNewcomer", () => BuddyBadgePacket.ShowToNewcomer(22), new BuddyBadgeMessage(2, 22, 0, null!));
        yield return Case("PartnerName", () => BuddyBadgePacket.PartnerName(22, 8001, "Second"), new BuddyBadgeMessage(3, 22, 8001, "Second"));
    }

    [TestCaseSource(nameof(BuddyBadgeAnswers))]
    public void BuddyBadgeAnswer(Func<ByteWriter> packet, BuddyBadgeMessage expected) {
        ByteReader reader = Wire(packet(), Inbound.BuddyBadge);
        Assert.That(BuddyBadgeMessage.Read(reader), Is.EqualTo(expected));
        AtEnd(reader);
    }

    [Test]
    public void WeddingBillboardAnswer() {
        var hall = new WeddingHall {
            Id = 82,
            MarriageId = 81,
            PackageId = 1,
            PackageHallId = 2,
            CeremonyTime = 3000,
            Public = true,
            ReserverAccountId = 21,
            ReserverCharacterId = 22,
            ReserverName = "Member",
            PartnerName = "Second",
        };
        ByteReader reader = Wire(WeddingBillboardPacket.Load([hall, hall]), Inbound.WeddingBillboard);

        WeddingBillboardEntry entry = ((WeddingBillboardMessage.List) WeddingBillboardMessage.Read(reader)).Entries[1];
        AtEnd(reader);
        Assert.That((entry.WeddingSn, entry.Ticket.HallSn, entry.Ticket.HallId, entry.Ticket.Time, entry.Ticket.Public, entry.Ticket.Groom, entry.Ticket.Bride),
            Is.EqualTo((81L, 82L, 2, 3000L, true, "Member", "Second")));
    }

    private static IEnumerable<TestCaseData> PremiumClubAnswers() {
        static TestCaseData Case(string name, Func<ByteWriter> packet, Func<PremiumClub, object> value, object expected) =>
            new TestCaseData(packet, value, expected).SetName($"PremiumClubAnswer_{name}");
        yield return Case("Activate", () => PremiumCubPacket.Activate(7, 9000), p => (p.PlayerId, p.EndTime), (7, 9000L));
        yield return Case("LoadItems", () => PremiumCubPacket.LoadItems([1, 5]), p => (p.BenefitIds.Count, p.BenefitIds[1]), (2, 5));
        yield return Case("ClaimItem", () => PremiumCubPacket.ClaimItem(5), p => p.BenefitIds.Single(), 5);
        yield return Case("LoadPackages", () => PremiumCubPacket.LoadPackages([(1, 2), (6, 3)]), p => (p.Goods.Count, p.Goods[1]), (2, (6, 3)));
        yield return Case("PurchasePackage", () => PremiumCubPacket.PurchasePackage(6), p => p.PurchasedGoodsId, 6);
    }

    [TestCaseSource(nameof(PremiumClubAnswers))]
    public void PremiumClubAnswer(Func<ByteWriter> packet, Func<PremiumClub, object> value, object expected) {
        ByteReader reader = Wire(packet(), Inbound.PremiumClub);
        PremiumClub read = PremiumClub.Read(reader, Client);
        AtEnd(reader);
        Assert.That(value(read), Is.EqualTo(expected));
    }
}
