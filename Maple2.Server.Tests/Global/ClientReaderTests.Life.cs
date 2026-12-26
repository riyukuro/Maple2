using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;
using ModelMaidProfile = Maple2.Model.Game.MaidProfile;
using ReadFieldMaid = Ms2.Net.Packets.FieldMaidPacket;
using ReadMaidCraft = Ms2.Net.Packets.MaidCraftItemPacket;
using ReadUserMaid = Ms2.Net.Packets.UserMaidPacket;
using ServerFieldMaid = Maple2.Server.Game.Packets.FieldMaidPacket;
using ServerMaidCraft = Maple2.Server.Game.Packets.MaidCraftItemPacket;
using ServerUserMaid = Maple2.Server.Game.Packets.UserMaidPacket;

namespace Maple2.Server.Tests.Global;

// Fishing, music, mastery, maids and the events' gifts: the global client reads them as the Korean one does, only
// under other numbers.
public partial class ClientReaderTests {
    private static T ReadAll<T>(ByteWriter packet, Inbound op, Func<ByteReader, T> read) {
        ByteReader reader = Wire(packet, op);
        T message = read(reader);
        AtEnd(reader);
        return message;
    }

    private static FishingMessage ReadFishing(ByteWriter packet) => ReadAll(packet, Inbound.Fishing, FishingMessage.Read);

    [Test]
    public void FishingReplies() {
        var fluid = new FieldFluidEntity(new FieldEntityId(1, 2, "a"), new Vector3(300, -450, 150), Vector3.Zero, 1, LiquidType.water, default, 0, false, true, MapAttribute.none);
        var tile = new FishingTile(fluid, 1000);
        var fish = new FishEntry(10000001) { TotalCaught = 7, TotalPrizeFish = 2, LargestSize = 345 };

        Assert.Multiple(() => {
            Assert.That(ReadFishing(FishingPacket.Prepare(91)), Is.EqualTo(new FishingMessage.Prepare(91)));
            Assert.That(ReadFishing(FishingPacket.Stop()), Is.EqualTo(new FishingMessage.Stop()));
            Assert.That(ReadFishing(FishingPacket.Error(FishingError.s_fishing_error_inventory_full)), Is.EqualTo(new FishingMessage.Error(7)));
            Assert.That(ReadFishing(FishingPacket.IncreaseMastery(10000001, 5, 40, CaughtFishType.Prize)), Is.EqualTo(new FishingMessage.Mastery(10000001, 40, 3, 5)));
            Assert.That(ReadFishing(FishingPacket.PrizeFish("Mei", 10000001)), Is.EqualTo(new FishingMessage.PrizeFish("Mei", 10000001, 0)));
            Assert.That(ReadFishing(FishingPacket.Start(5000, true)), Is.InstanceOf<FishingMessage.Bite>());
            Assert.That(ReadFishing(FishingPacket.Auto(true)), Is.EqualTo(new FishingMessage.AutoFishing(true)));

            var cubes = (FishingMessage.Cubes) ReadFishing(FishingPacket.LoadTiles([tile], true));
            Assert.That((cubes.Append, cubes.Items.Count, cubes.Items[0].FishId), Is.EqualTo((true, 1, 10000001)));
            var list = (FishingMessage.List) ReadFishing(FishingPacket.LoadAlbum([fish]));
            Assert.That(list.Fishes, Is.EqualTo(new[] { new FishingMessage.Record(10000001, 7, 2, 345) }));
            var caught = (FishingMessage.Result) ReadFishing(FishingPacket.CatchFish(10000001, 345, true, fish));
            Assert.That((caught.FishId, caught.Size, caught.Success, caught.Auto, caught.Fish), Is.EqualTo((10000001u, 345u, true, true, (FishingMessage.Record?) list.Fishes[0])));
            var lost = (FishingMessage.Result) ReadFishing(FishingPacket.CatchFish(10000001, 345, false, null));
            Assert.That((lost.Success, lost.Fish), Is.EqualTo((false, (FishingMessage.Record?) null)));
            var items = (FishingMessage.CatchItems) ReadFishing(FishingPacket.CatchItem([new Item(TestGameSession.Metadata(GearId), 1, 3)]));
            Assert.That(items.Rewards, Is.EqualTo(new[] { (GearId, 3) }));
        });
    }

    private static InstrumentMessage ReadInstrument(ByteWriter packet) => ReadAll(packet, Inbound.PlayInstrument, InstrumentMessage.Read);

    [Test]
    public void InstrumentReplies() {
        var at = new Vector3(150, -300, 450);
        var written = new Item(TestGameSession.Metadata(GearId)) { Uid = 55, Music = new ItemCustomMusicScore { Title = "Song", Mml = "MML@t120cde;" } };
        var instrument = new FieldInstrument(null!, 9, new InstrumentMetadata(1, 2, 3, 4, 41, 1)) { OwnerId = 77, Position = at, StartTick = 1234, Score = written };

        Assert.Multiple(() => {
            Assert.That(ReadInstrument(InstrumentPacket.StartImprovise(instrument)), Is.EqualTo(new InstrumentMessage.Program(9, 77, at, 41, 1)));
            Assert.That(ReadInstrument(InstrumentPacket.Improvise(instrument, 0x403c90)), Is.EqualTo(new InstrumentMessage.Note(9, 77, 0x403c90)));
            Assert.That(ReadInstrument(InstrumentPacket.StopImprovise(instrument)), Is.EqualTo(new InstrumentMessage.Stop(9, 77, false)));
            Assert.That(ReadInstrument(InstrumentPacket.StopScore(instrument)), Is.EqualTo(new InstrumentMessage.Stop(9, 77, true)));
            Assert.That(ReadInstrument(InstrumentPacket.StartScore(instrument, written)),
                Is.EqualTo(new InstrumentMessage.ScoreStart(1, 9, 77, at, 1234, 41, 1, false, "MML@t120cde;")));
            Assert.That(ReadInstrument(InstrumentPacket.LeaveEnsemble()), Is.EqualTo(new InstrumentMessage.EnsembleCancelled()));
            Assert.That(ReadInstrument(InstrumentPacket.RemainUses(55, 4)), Is.EqualTo(new InstrumentMessage.ScoreValue(55, 4)));
            Assert.That(ReadInstrument(InstrumentPacket.ViewScore(55, "MML@c;")), Is.EqualTo(new InstrumentMessage.ScoreText(55, "MML@c;")));
            Assert.That(ReadInstrument(InstrumentPacket.Fireworks(9)), Is.EqualTo(new InstrumentMessage.ConcertFirework(9)));
        });
    }

    private static MasteryMessage ReadMastery(ByteWriter packet) => ReadAll(packet, Inbound.Mastery, MasteryMessage.Read);

    [Test]
    public void MasteryReplies() {
        // The reward notice takes an item and its grade.
        ItemComponent[] items = [new(GearId, 4, 3, ItemTag.None)];

        Assert.Multiple(() => {
            Assert.That(ReadMastery(MasteryPacket.UpdateMastery(MasteryType.Gathering, 120, 2)), Is.EqualTo(new MasteryMessage.ExpChanged((int) MasteryType.Gathering, 120, 2)));
            var reward = (MasteryMessage.RewardReceived) ReadMastery(MasteryPacket.ClaimReward(401, items));
            Assert.That((reward.RewardId, reward.Items.Single()), Is.EqualTo((401, (GearId, 4))));
            var crafted = (MasteryMessage.Crafted) ReadMastery(MasteryPacket.GetCraftedItem(MasteryType.Fishing, items));
            Assert.That((crafted.Type, crafted.Items.Single()), Is.EqualTo((1, (GearId, 4))));
            Assert.That(ReadMastery(MasteryPacket.Error(MasteryError.s_mastery_error_lack_item)), Is.EqualTo(new MasteryMessage.Result(4)));
        });
    }

    private static Maid Maid() => new() {
        Uid = 31,
        OwnerId = 12,
        ItemId = 50400001,
        MaidId = 8,
        CreationTime = 1_000,
        ExpiryTime = 9_000,
        Mood = 60,
        Level = 3,
        Exp = 250,
        MoodTime = 2_000,
        AffinityTime = 3_000,
        Profile = new ModelMaidProfile { Name = "Ann", OwnerName = "Mei", Hobby = "Tea" },
        CraftRecipeId = 71,
        CraftStartTime = 4_000,
        CraftDuration = 600,
    };

    private static void IsMaid(MaidRecord read) {
        Assert.That((read.Uid, read.ItemId, read.MaidId, read.Mood, read.Level, read.Exp, read.ExpireTime), Is.EqualTo((31L, 50400001, 8, 60, 3, 250, 9_000L)));
        Assert.That((read.Time38, read.Time40), Is.EqualTo((2_000L, 3_000L)));
        Assert.That((read.Profile.Name, read.Profile.OwnerName, read.Profile.Hobby), Is.EqualTo(("Ann", "Mei", "Tea")));
    }

    [Test]
    public void MaidReplies() {
        ReadUserMaid Own(ByteWriter packet) => ReadAll(packet, Inbound.UserMaid, ReadUserMaid.Read);
        ReadFieldMaid InField(ByteWriter packet) => ReadAll(packet, Inbound.FieldMaid, ReadFieldMaid.Read);

        Assert.Multiple(() => {
            IsMaid(((ReadUserMaid.List) Own(ServerUserMaid.List([Maid()]))).Maids.Single());
            IsMaid(((ReadUserMaid.Add) Own(ServerUserMaid.Add(Maid()))).Maid);
            IsMaid(((ReadUserMaid.Update) Own(ServerUserMaid.Update(Maid()))).Maid);
            Assert.That(Own(ServerUserMaid.Remove(31)), Is.EqualTo(new ReadUserMaid.Remove(31)));
            Assert.That(Own(ServerUserMaid.Property(9)), Is.EqualTo(new ReadUserMaid.Property(9)));
            IsMaid(((ReadFieldMaid.Add) InField(ServerFieldMaid.Add(Maid()))).Maid);
            Assert.That(InField(ServerFieldMaid.Remove(31)), Is.EqualTo(new ReadFieldMaid.Remove(31)));
        });
    }

    [Test]
    public void MaidCraftReplies() {
        ReadMaidCraft Craft(ByteWriter packet) => ReadAll(packet, Inbound.MaidCraftItem, ReadMaidCraft.Read);
        var record = new ManufactureRecord(31, 31, 71, 4_000, 600, 600);

        Assert.Multiple(() => {
            Assert.That(((ReadMaidCraft.List) Craft(ServerMaidCraft.List([Maid()]))).Crafts, Is.EqualTo(new[] { record }));
            Assert.That(((ReadMaidCraft.Set) Craft(ServerMaidCraft.Add(Maid()))).Craft, Is.EqualTo(record));
            Assert.That(Craft(ServerMaidCraft.Remove(31)), Is.EqualTo(new ReadMaidCraft.Remove(31)));
            Assert.That(Craft(ServerMaidCraft.CancelResult(2)), Is.EqualTo(new ReadMaidCraft.Result(10, 2)));
            var reward = (ReadMaidCraft.Reward) Craft(ServerMaidCraft.Reward(GearId, 3, 4, 50, true));
            Assert.That((reward.ItemId, reward.Amount, reward.Rarity, reward.Exp, reward.Jackpot), Is.EqualTo((GearId, 3, (byte) 4, 50, (byte) 1)));
        });
    }

    [Test]
    public void AttendanceReplies() {
        AttendanceMessage Read(ByteWriter packet) => ReadAll(packet, Inbound.Attendance, AttendanceMessage.Read);

        Assert.Multiple(() => {
            Assert.That(Read(AttendancePacket.RefreshAll()), Is.EqualTo(new AttendanceMessage.RefreshAll()));
            Assert.That(((AttendanceMessage.StartedEvents) Read(AttendancePacket.StartedEvents([(21, 5_000L), (22, 6_000L)]))).Events, Is.EqualTo(new[] { (21, 5_000L), (22, 6_000L) }));
            Assert.That(Read(AttendancePacket.SelectEvent(21)), Is.EqualTo(new AttendanceMessage.SelectEvent(21)));
            Assert.That(Read(AttendancePacket.Error(AttendanceError.s_attendGift_payAttend_result_lackMerat)), Is.EqualTo(new AttendanceMessage.Error(2)));
        });
    }

    [Test]
    public void EventRewardReplies() {
        EventRewardGrant Grant(ByteWriter packet) => ReadAll(packet, Inbound.EventReward, EventRewardGrant.Read);
        BingoStateMessage Bingo(ByteWriter packet) => ReadAll(packet, Inbound.EventReward, BingoStateMessage.Read);
        var item = new RewardItem(GearId, 4, 3);
        // The list names the rarity, the snowman's the amount.
        (int, int)[] rarity = [(GearId, 4)];
        (int, int)[] amount = [(GearId, 3)];

        Assert.Multiple(() => {
            EventRewardGrant read = Grant(EventRewardPacket.ClaimStampReward([item]));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 0, rarity)));
            read = Grant(EventRewardPacket.ClaimStampCompleteReward([item]));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 1, rarity)));
            read = Grant(EventRewardPacket.ClaimTimeRunFinalReward(item));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 3, rarity)));
            read = Grant(EventRewardPacket.ClaimTimeRunStepReward(item));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 4, rarity)));
            read = Grant(EventRewardPacket.FlipGalleryCard(5));
            Assert.That((read.Mode, read.Index), Is.EqualTo(((byte) 7, 5)));
            read = Grant(EventRewardPacket.ClaimGalleryQuestReward(6));
            Assert.That((read.Mode, read.Index), Is.EqualTo(((byte) 8, 6)));
            read = Grant(EventRewardPacket.ClaimGalleryReward([item]));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 9, rarity)));
            read = Grant(EventRewardPacket.ClaimSnowmanReward(false, [item]));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 12, amount)));
            read = Grant(EventRewardPacket.ClaimSnowmanReward(true, [item]));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 13, amount)));
            read = Grant(EventRewardPacket.ClaimBingoReward([item]));
            Assert.That((read.Mode, read.Items), Is.EqualTo(((byte) 0x17, rarity)));

            Assert.That(ReadAll(EventRewardPacket.OpenEventBox(true), Inbound.EventReward, EventRewardMessage.Read).Ok, Is.True);
            BingoStateMessage open = Bingo(EventRewardPacket.OpenBingo(3, "1,2", "0", [7, 8, 9]));
            Assert.That((open.Stage, open.Checked, open.Received, open.Called), Is.EqualTo((3, "1,2", "0", new[] { 7, 8, 9 })));
            BingoStateMessage update = Bingo(EventRewardPacket.UpdateBingo("1,2,7", "0,1"));
            Assert.That((update.Mode, update.Checked, update.Received), Is.EqualTo(((byte) 0x15, "1,2,7", "0,1")));
        });
    }

    // The global client has no long-term attendance: its replies are not sent.
    [Test]
    public void LongTermAttendIsNotSent() {
        Assert.Multiple(() => {
            Assert.That(WireNumbers.HasGms2(EventRewardPacket.ClaimLongTermAttendReward().ToArray(), out _), Is.False);
            Assert.That(WireNumbers.HasGms2(EventRewardPacket.LongTermAttend().ToArray(), out _), Is.False);
            Assert.That(WireNumbers.HasGms2(EventRewardPacket.LongTermAttendPoint().ToArray(), out _), Is.False);
        });
    }

    [Test]
    public void MicrogameReplies() {
        MicrogameMessage Read(ByteWriter packet) => ReadAll(packet, Inbound.Microgame, reader => MicrogameMessage.Read(reader));

        Assert.Multiple(() => {
            Assert.That(Read(MicrogamePacket.Banner()), Is.EqualTo(new RpsBannerMessage()));
            Assert.That(Read(MicrogamePacket.Invite(5)), Is.EqualTo(new RpsRequestReceived(5)));
            Assert.That(Read(MicrogamePacket.InviteSent(5)), Is.EqualTo(new RpsRequestSentMessage(5)));
            Assert.That(Read(MicrogamePacket.Accepted(5)), Is.EqualTo(new RpsAcceptedMessage(5)));
            Assert.That(Read(MicrogamePacket.Declined(5)), Is.EqualTo(new RpsDeclinedMessage(5)));
            Assert.That(Read(MicrogamePacket.Round()), Is.EqualTo(new RpsResetMessage()));
            Assert.That(Read(MicrogamePacket.Cancelled(5)), Is.EqualTo(new RpsRequestStaleMessage(5)));
            Assert.That(Read(MicrogamePacket.Failed(5, 2)), Is.EqualTo(new RpsFailedMessage(5, 2)));
            Assert.That(Read(MicrogamePacket.Result(1, 2, 3)), Is.EqualTo(new RpsCardPlayed(1, 2, 3)));
            Assert.That(((RpsRewardList) Read(MicrogamePacket.Rewards([new RewardItem(GearId, 4, 3)]))).Items.Single().ItemId, Is.EqualTo(GearId));

            Assert.That(Read(MicrogamePacket.CoupleDanceBanner(21)), Is.EqualTo(new DanceBannerMessage(21)));
            Assert.That(Read(MicrogamePacket.CoupleDanceInvite(21, 5)), Is.EqualTo(new DanceRequestReceived(21, 5)));
            Assert.That(Read(MicrogamePacket.CoupleDanceInviteSent(21, 5)), Is.EqualTo(new DanceRequestSentMessage(21, 5)));
            Assert.That(Read(MicrogamePacket.CoupleDanceAccepted(21, 5)), Is.EqualTo(new DanceAcceptedMessage(21, 5)));
            Assert.That(Read(MicrogamePacket.CoupleDanceDeclined(21, 5)), Is.EqualTo(new DanceDeclinedMessage(21, 5)));
            Assert.That(Read(MicrogamePacket.CoupleDanceCancelled(21, 5)), Is.EqualTo(new DanceCancelledMessage(21, 5)));
            Assert.That(Read(MicrogamePacket.CoupleDanceFailed(21, 5, 2)), Is.EqualTo(new DanceFailedMessage(21, 5, 2)));
            Assert.That(Read(MicrogamePacket.CoupleDanceResult(21, 4, true, 1, 2)), Is.EqualTo(new DanceAnswerMessage(21, 4, true, 1, 2)));
        });
        short[] stages = [3, 1, 2];
        ByteReader reader = Wire(MicrogamePacket.CoupleDanceStart(21, stages), Inbound.Microgame);
        var start = (DanceStartMessage) MicrogameMessage.Read(reader, stages.Length);
        Assert.That((start.Value, start.Stages), Is.EqualTo((21, new ushort[] { 3, 1, 2 })));
        AtEnd(reader);
    }
}
