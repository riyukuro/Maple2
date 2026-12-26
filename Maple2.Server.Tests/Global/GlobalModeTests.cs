using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Login.Session;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Maple2.Server.Tests.Login;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Global;

// What the packet classes write for the global client. Run with CLIENT_VERSION=12 in the environment.
public class GlobalModeTests {
    [OneTimeSetUp]
    public void OneTimeSetUp() {
        if (!ClientVersion.IsGms2) Assert.Ignore("CLIENT_VERSION=12 needed");
    }

    private static readonly MergeRoll Roll = new(BasicAttribute.Strength, SpecialAttribute.None, 5);

    // The modes only the Korean client has: the packet class says so, and Send lets none through.
    private static readonly (string Name, Func<ByteWriter> Packet)[] Lacking = [
        ("Trigger mode 6", () => TriggerPacket.LookCenterCamera(Vector3.One, 1, 2)),
        ("Trigger mode 6", () => TriggerPacket.LookCenterCameraInnerCheck(true)),
        ("Trigger mode 6", () => TriggerPacket.LookCenterCameraYaw(true, 1)),
        ("Party mode 56", () => PartyPacket.DungeonRoomCreate(1)),
        ("MeretMarket mode 114", () => MeretMarketPacket.RandomCouponPick(1, default!)),
        ("GuideObject mode 3", () => GuideObjectPacket.Release(null!)),
        ("ResponseRide mode 6", () => RidePacket.RideAlone(1, true)),
        ("HideAndSeek mode 1", () => HideAndSeekPacket.HideProps([1])),
        ("ItemMerge mode 0", ItemMergePacket.NoPendingChoice),
        ("ItemMerge mode 0", () => ItemMergePacket.PendingChoice(1, 2, Roll)),
        ("ItemMerge mode 0", () => ItemMergePacket.PendingItemMissing(1)),
        ("ItemMerge mode 4", () => ItemMergePacket.Choice(Roll)),
        ("ChangeAttributes mode 4", () => ChangeAttributesPacket.StageItem(1, [])),
        ("ChangeAttributes mode 6", ChangeAttributesPacket.NoPending),
        ("ChangeAttributes mode 6", () => ChangeAttributesPacket.PendingItemGone(1)),
        ("ChangeAttributes mode 6", () => ChangeAttributesPacket.PendingItem(null!)),
        ("EventReward mode 25", EventRewardPacket.ClaimLongTermAttendReward),
        ("EventReward mode 26", EventRewardPacket.LongTermAttend),
        ("EventReward mode 27", EventRewardPacket.LongTermAttendPoint),
    ];

    [Test]
    public void AModeTheClientLacks_IsNotSent() {
        Assert.Multiple(() => {
            foreach ((string name, Func<ByteWriter> packet) in Lacking) {
                Assert.That(WireNumbers.HasGms2(packet().ToArray(), out string lacked), Is.False, name);
                Assert.That(lacked, Is.EqualTo(name));
            }
        });
    }

    // CSceneStateGame::OnHideAndSeek of the global client: without the props to hide every later mode is one lower, and
    // the watch dialog has no fold flag. An arcade closes its life gauge with 2 at the end.
    [Test]
    public void HideAndSeek_HasTheClientsModes() {
        static string Sent(ByteWriter packet) => Convert.ToHexString(WireNumbers.ForGms2(packet.ToArray())!);
        Assert.Multiple(() => {
            Assert.That(Sent(HideAndSeekPacket.Info(5, true, false, 9, 2, 2)), Is.EqualTo("2D01" + "00" + "05000000" + "010000" + "0900000000000000" + "02000000" + "02"));
            Assert.That(Sent(HideAndSeekPacket.LifeBar(5, 1, 3, 2, 3)), Is.EqualTo("2D01" + "01" + "05000000" + "0100" + "03000000" + "02000000" + "03000000"));
            Assert.That(Sent(HideAndSeekPacket.End(5)), Is.EqualTo("2D01" + "02" + "05000000"));
            Assert.That(Sent(HideAndSeekPacket.Life(5, 2, 3)), Is.EqualTo("2D01" + "03" + "05000000" + "02000000" + "03000000"));
            Assert.That(Sent(HideAndSeekPacket.AddSkillSet(5, 7)), Is.EqualTo("2D01" + "04" + "05000000" + "07000000"));
            Assert.That(Sent(HideAndSeekPacket.RemoveSkillSet(5, 7)), Is.EqualTo("2D01" + "05" + "05000000" + "07000000"));
            Assert.That(Sent(HideAndSeekPacket.Watch(5, 7, true, true)), Is.EqualTo("2D01" + "06" + "05000000" + "07000000" + "01"));
            Assert.That(Sent(HideAndSeekPacket.Result(5, 2, 7, 3)), Is.EqualTo("2D01" + "07" + "05000000" + "02000000" + "07000000" + "00000000" + "03000000"));
        });
    }

    [Test]
    public void APrivateHome_IsAFailedVisit() {
        Assert.That(EnterUgcMapPacket.Private().ToArray(), Is.EqualTo(EnterUgcMapPacket.VisitFailed().ToArray()));
    }

    [Test]
    public void ErrorCodes_AreTheClients() {
        Assert.That(ShopPacket.Error(ShopError.s_err_lack_meso).ToArray()[3], Is.EqualTo(10));
        Assert.That(BeautyPacket.Error(BeautyError.s_beauty_msg_error_color).ToArray()[3], Is.EqualTo(11));
        Assert.That(MeretMarketPacket.Error(0, MeretMarketError.BanWord).ToArray()[4], Is.EqualTo(0xA9));
        Assert.That(MeretMarketPacket.FailPurchase(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0x95).ToArray()[^4], Is.EqualTo(0x94));
    }

    // The enum is the global client's own list of texts.
    [Test]
    public void ServerTexts_KeepTheirNumber() {
        foreach (StringCode code in Enum.GetValues<StringCode>()) {
            Assert.That(StringCodeMap.ToClient(code), Is.EqualTo((int) code));
        }
        var writer = new ByteWriter();
        writer.WriteClass<InterfaceText>(new InterfaceText(StringCode.s_item_err_drop));
        Assert.That(new ByteReader(writer.ToArray(), 5).ReadInt(), Is.EqualTo((int) StringCode.s_item_err_drop));
    }

    // An ability behind the client's last one is left out, and the count says so.
    [Test]
    public void AnAbilityTheClientLacks_IsLeftOut() {
        Dictionary<SpecialAttribute, SpecialOption> known = new() { [SpecialAttribute.ReduceGameItemSocketUnlockFee] = new SpecialOption(3) };
        Dictionary<SpecialAttribute, SpecialOption> more = new(known) { [SpecialAttribute.CriticalRateIgnoreLimit] = new SpecialOption(7), [SpecialAttribute.HealDoneReduction] = new SpecialOption(8) };
        Assert.That(Bytes(new ItemStats([], [[], more])), Is.EqualTo(Bytes(new ItemStats([], [[], known]))));
        Assert.That(Bytes(new ItemLimitBreak(1, new Dictionary<BasicAttribute, BasicOption>(), more)),
            Is.EqualTo(Bytes(new ItemLimitBreak(1, new Dictionary<BasicAttribute, BasicOption>(), known))));
    }

    private static byte[] Bytes<T>(T part) where T : IByteSerializable {
        var writer = new ByteWriter();
        writer.WriteClass<T>(part);
        return writer.ToArray();
    }

    // Behind an item's amount: the titles collected of a title item, whose options the client turns on once the count is
    // reached (read unsigned: -1 would always reach it), and then the -1 the Korean item has there.
    [Test]
    public void AnItemsTitleCount_IsNone() {
        var item = new Item(TestGameSession.Metadata(11300001), 4, 3);
        var packet = new ByteReader(Bytes(item), 0);
        Assert.That((packet.ReadInt(), packet.ReadInt(), packet.ReadInt(), packet.ReadLong()), Is.EqualTo((3, 0, -1, item.CreationTime)));
    }

    // The event mails are only the id of a text. The Korean events' ids are not in the global text table, whose client shows
    // the number instead: such a mail is not sent. An id of the host's own is.
    [Test]
    public void EventMailsWithKoreanTexts_ComeOnlyForAnItem() {
        const long now = 1794484800;
        Assert.Multiple(() => {
            // The returner gift has an item: its mail comes without the text.
            Assert.That(Mails(160331001, 170531002, 170531001), Is.EqualTo(new[] { "" }));
            Assert.That(Mails(160331001, 170531002, 160616101), Is.EqualTo(new[] { "" }));
            Assert.That(Mails(1, 2, 3), Is.EqualTo(new[] { "1", "2", "3" }));
        });

        static string[] Mails(int firstConnect, int returnUser, int yearRound) {
            GameEventMetadata[] running = [
                Row(1, GameEventType.CharacterFirstConnect, new CharacterFirstConnectMail(firstConnect)),
                Row(2, GameEventType.SendMail, new SendMailEvent("ReturnUser", returnUser, MailType.Notice, 90)),
                Row(3, GameEventType.ReturnUserYearRound, new ReturnUserYearRound(yearRound, new RewardItem(20303031, 1, 1), 30, 90)),
            ];
            const long lastOnline = now - 100 * 86400;
            return EventMailRules.FirstConnect(running, 1)
                .Concat(EventMailRules.ReturnUser(running, 1, lastOnline, now))
                .Concat(EventMailRules.YearRound(running, 1, lastOnline, now, _ => null).Select(gift => gift.Mail))
                .Select(mail => mail.Content).ToArray();
        }

        static GameEventMetadata Row(int id, GameEventType type, GameEventData data) =>
            new(id, type, DateTime.MinValue, DateTime.MaxValue, TimeSpan.Zero, TimeSpan.Zero, [], data, "", "", "", "");
    }

    // The mails of the Mapleopoly tickets (the daily login's and the play time's) have no text in the global client either.
    // They bring items, so they come, with no text instead of its number.
    [TestCase(200926008, "")]
    [TestCase(20021201, "20021201")]
    public void AnItemMailWithoutAText_ComesWithoutTheNumber(int text, string content) {
        const int ticket = 30001179;
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(ticket));
        test.AddEvent(120153, GameEventType.DailyLoginReward, new DailyLoginReward(text, [new RewardItem(ticket, 1, 2)]));
        GameSession session = test.Start();

        session.GameEvent.Update(1000);

        using var context = new Ms2Context(test.Options);
        long id = context.Mail.Single(mail => mail.ReceiverId == test.CharacterId).Id;
        using var db = test.Storage.Context();
        Mail stored = db.GetMail(id, test.CharacterId)!;
        Assert.Multiple(() => {
            Assert.That(stored.Content, Is.EqualTo(content));
            Assert.That(stored.Items.Select(item => (item.Id, item.Amount)), Is.EqualTo(new[] { (ticket, 2) }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The servers' own bytes of an item (a guild storage gift on its way to the World) have one layout with either client:
    // they are read again by this server.
    [Test]
    public void ItemRolls_ComeBack() {
        const int itemId = 11300001;
        var rolled = new Item(TestGameSession.Metadata(itemId), 4, 1) {
            Stats = new ItemStats([[], [], new() { [BasicAttribute.Strength] = new BasicOption(17), [BasicAttribute.Piercing] = new BasicOption(16) }],
                [[], [], new() { [SpecialAttribute.BossNpcDamage] = new SpecialOption(25) }]),
        };
        var bare = new Item(TestGameSession.Metadata(itemId), 4, 1);
        Assert.That(ItemRolls.Apply(bare, ItemRolls.Write(rolled)), Is.True);
        Assert.That(bare.Stats![ItemStats.Type.Random].ToString(), Is.EqualTo(rolled.Stats[ItemStats.Type.Random].ToString()));
    }

    // The bag's sort and expand are 10 and 11; 6 to 9 are nobody's, and 6 and 7 must not come out as a drop.
    [Test]
    public void ABagCommandTheClientLacks_DropsNothing() {
        const int itemId = 40100001;
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(itemId, type: 4, slotMax: 10));
        GameSession session = test.Start();
        Assert.That(session.Item.Inventory.Add(session.Field!.ItemDrop.CreateItem(itemId, amount: 5)!, commit: true), Is.True);
        Item stack = session.Item.Inventory.Find(itemId).Single();
        for (byte command = 6; command < 10; command++) {
            byte sent = command;
            new ItemInventoryHandler().Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(sent);
                writer.WriteLong(stack.Uid);
                writer.WriteInt(1);
            }));
            Assert.That(session.Item.Inventory.Find(itemId).Sum(item => item.Amount), Is.EqualTo(5), $"command {command}");
        }
    }

    // The hello's answer: the global client writes its region as a short (8 bytes); a client that follows the open servers
    // writes one byte. The offer of extensions behind it is read after either.
    [TestCase(true, false)]
    [TestCase(true, true)]
    [TestCase(false, false)]
    [TestCase(false, true)]
    public void TheRegionOfTheHello_IsOneByteOrTwo(bool asShort, bool asks) {
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        session.WriteHello();
        IByteReader answer = TestGameSession.Packet(writer => {
            writer.WriteInt((int) Session.VERSION);
            writer.WriteShort(47);
            writer.WriteByte(2);
            if (asShort) writer.WriteByte(0);
            if (asks) ExtensionBlock.Write(writer, ExtensionSet.Of(ServerExtension.ChannelLoad));
        });

        new Maple2.Server.Login.PacketHandlers.ResponseVersionHandler().Handle(session, answer);

        Assert.That(answer.Available, Is.Zero);
        Assert.That(session.Extensions.Has(ServerExtension.ChannelLoad), Is.EqualTo(asks));
        session.Dispose();
    }
}
