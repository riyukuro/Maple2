using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Service;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using DungeonRoomRecord = Ms2.Net.Packets.DungeonRoomRecord;
using ReadReward = Ms2.Net.Packets.DungeonRewardPacket;
using ReadStage = Ms2.Net.Packets.RoomStageDungeonPacket;
using RewardPacket = Maple2.Server.Game.Packets.DungeonRewardPacket;
using StagePacket = Maple2.Server.Game.Packets.RoomStageDungeonPacket;

namespace Maple2.Server.Tests.Global;

// The dungeon packets of the global client: the records, the result, the errors and the room's stage as its readers
// take them, and the dungeon window's requests as its writers send them.
public partial class ClientReaderTests {
    private const int Room = 23050003;
    private const long Leader = 0x0102030405060708;

    // The body as the client gets it, for a packet whose reader here is one of the plain ones.
    private static byte[] Body(ByteWriter packet, ushort number) {
        byte[] sent = WireNumbers.ForGms2(packet.ToArray())!;
        Assert.That(BitConverter.ToUInt16(sent), Is.EqualTo(number));
        return sent[sizeof(ushort)..];
    }

    private static ByteReader Request(IOutPacket packet, RecvOp op) {
        var writer = new ByteWriter();
        writer.Write<ushort>(Client.Number(packet.Op));
        packet.Write(writer);
        byte[] bytes = writer.ToArray();
        WireNumbers.ReadGms2(bytes, bytes.Length);
        Assert.That((RecvOp) BitConverter.ToUInt16(bytes), Is.EqualTo(op));
        return new ByteReader(bytes, sizeof(ushort));
    }

    private static RoomDungeonReply DungeonReply(ByteWriter packet) {
        ByteReader reader = Wire(packet, Inbound.RoomDungeon);
        RoomDungeonReply reply = RoomDungeonReply.Read(reader, Client);
        AtEnd(reader);
        return reply;
    }

    // Both forms end with one int more than the Korean client reads: 11 and 5 bytes.
    [Test]
    public void DungeonStage() {
        ByteReader set = Wire(StagePacket.Set(Room, 2, true), Inbound.RoomStageDungeon);
        Assert.That(set.Available, Is.EqualTo(11));
        Assert.That(ReadStage.Read(set, Client), Is.EqualTo(new ReadStage(true, Room, 2, true)));
        AtEnd(set);

        ByteReader clear = Wire(StagePacket.Clear(), Inbound.RoomStageDungeon);
        Assert.That(clear.Available, Is.EqualTo(5));
        Assert.That(ReadStage.Read(clear, Client).Create, Is.False);
        AtEnd(clear);
    }

    // The expiry is read before the week's score, and a record without a score has -1 in both scores.
    [Test]
    public void DungeonRecords() {
        var record = new DungeonRecord(Room) {
            UnionCooldownTimestamp = 0x41,
            UnionClears = 1,
            UnionSubClears = 2,
            UnionSubCooldownTimestamp = 0x42,
            ExtraSubClears = 3,
            ExtraClears = 4,
            ExtraCooldownTimestamp = 0x43,
            TotalClears = 0x44,
            LifetimeRecord = 960,
            CurrentRecord = 0x45,
            CooldownTimestamp = 0x46,
            Flag = DungeonRecordFlag.Favorite,
        };
        var expected = new DungeonRoomRecord(Room, 0x41, 1, 2, 0x42, 3, 4, 0x43, 0x44, 960, 0x46, 0x45, 2);

        RoomDungeonReply one = DungeonReply(DungeonRoomPacket.Update(record));
        Assert.That(one.Kind, Is.EqualTo(RoomDungeonKind.AddRecord));
        Assert.That(one.Record, Is.EqualTo(expected));

        RoomDungeonReply all = DungeonReply(DungeonRoomPacket.Load(new Dictionary<int, DungeonRecord> { [Room] = record, [Room + 1] = new(Room + 1) }));
        Assert.That(all.Kind, Is.EqualTo(RoomDungeonKind.Records));
        Assert.That(all.Records[0], Is.EqualTo(expected with { Key = Room }));
        Assert.That((all.Records[1].LifetimeRecord, all.Records[1].CurrentRecord, all.Records[1].Cooldown), Is.EqualTo(((short) -1, (short) -1, 0L)));
    }

    [Test]
    public void DungeonNoticesAndErrors() {
        RoomDungeonReply notice = DungeonReply(DungeonRoomPacket.Modify(DungeonRoomModify.ChangeToExpert, Room));
        Assert.That((notice.Kind, notice.NoticeKind, notice.NoticeValue), Is.EqualTo((RoomDungeonKind.RewardNotice, (byte) 4, Room)));

        RoomDungeonReply error = DungeonReply(DungeonRoomPacket.Error(DungeonRoomError.s_room_party_err_cooldown, 0x52));
        Assert.That((error.Kind, error.Error, error.ErrorArg), Is.EqualTo((RoomDungeonKind.Error, (int) DungeonRoomError.s_room_party_err_cooldown, 0x52)));

        RoomDungeonReply refresh = DungeonReply(DungeonRoomPacket.UnitedRewardReset());
        Assert.That(refresh.Mode, Is.EqualTo(RoomDungeonReply.Gms2WeeklyRefreshMode));

        RoomDungeonReply boost = DungeonReply(DungeonRoomPacket.BoostState(0x61, Leader));
        Assert.That((boost.Kind, boost.BoostA, boost.BoostB), Is.EqualTo((RoomDungeonKind.BoostState, 0x61L, Leader)));
    }

    [Test]
    public void DungeonSeasonRewards() {
        var reward = new DungeonRankReward(15) { RankClaimed = 2, ExpiryTimestamp = 0x54 };
        var expected = new DungeonRankRewardEntry(15, 2, 0x54);

        RoomDungeonReply all = DungeonReply(DungeonRoomPacket.RankRewards(new Dictionary<int, DungeonRankReward> { [15] = reward }));
        Assert.That(all.Kind, Is.EqualTo(RoomDungeonKind.Rewards));
        Assert.That(all.Rewards, Is.EqualTo(new[] { expected with { Key = 15 } }));

        RoomDungeonReply one = DungeonReply(DungeonRoomPacket.RankReward(reward));
        Assert.That((one.Kind, one.Reward), Is.EqualTo((RoomDungeonKind.AddReward, expected)));
    }

    [Test]
    public void DungeonClosingPhoto() {
        var result = new DungeonUserResult(Leader, DungeonAccumulationRecordType.BossFinalBlows, 1) { MissionRank = DungeonMissionRank.None };
        RoomDungeonReply photo = DungeonReply(DungeonRoomPacket.DungeonResult(DungeonState.Clear, new Dictionary<long, DungeonUserResult> { [Leader] = result }));
        Assert.That((photo.Kind, photo.Result), Is.EqualTo((RoomDungeonKind.ClosingPhoto, (byte) DungeonState.Clear)));
        Assert.That(photo.Closing, Is.EqualTo(new[] { new ClosingPhotoEntry(Leader, -1, 3, 1) }));
    }

    [Test]
    public void DungeonResultWindow() {
        var record = new DungeonUserRecord(Room, Leader) {
            IsDungeonSuccess = true,
            WithParty = true,
            TotalSeconds = 321,
            HighestScore = 700,
            Score = 960,
            Flag = DungeonBonusFlag.Clear | DungeonBonusFlag.Helper,
        };
        record.Rewards[DungeonRewardType.Meso] = 5000;
        record.Rewards[DungeonRewardType.Exp] = 6000;
        record.RewardItems.Add(new RewardItem(GearId, 4, 1));
        record.BonusRewards[DungeonRewardType.Meso] = 70;

        ByteReader reader = Wire(RewardPacket.Dungeon(record), Inbound.DungeonReward);
        ReadReward read = ReadReward.Read(reader);
        AtEnd(reader);
        Assert.Multiple(() => {
            Assert.That((read.Win, read.RoomId, read.Party, read.Seconds), Is.EqualTo((true, Room, true, 321)));
            Assert.That((read.BestScore, read.RunScore), Is.EqualTo((700, 960)));
            Assert.That(Enumerable.Range(0, 32).Where(read.IsBitSet), Is.EqualTo(new[] { 1, 4 }));
            Assert.That((read.Main.GetMeso(), read.Main.GetExp()), Is.EqualTo((5000L, 6000L)));
            Assert.That(read.Main.Items.Select(item => (item.ItemId, item.Count, item.Rank)), Is.EqualTo(new[] { (GearId, 1, 4) }));
            Assert.That(read.Bonus.GetMeso(), Is.EqualTo(70));
        });
    }

    // A recorded fail has no reward line at all (count 0), where a clear has three.
    [Test]
    public void DungeonResultWindowOfAFail() {
        var record = new DungeonUserRecord(Room, Leader) { IsDungeonSuccess = false, TotalSeconds = 172, HighestScore = 2500, Score = 1000 };

        ByteWriter packet = RewardPacket.Dungeon(record);
        Assert.That(packet.Length, Is.EqualTo(41)); // the four counts, all 0, end it
        ByteReader reader = Wire(packet, Inbound.DungeonReward);
        ReadReward read = ReadReward.Read(reader);
        AtEnd(reader);
        Assert.That((read.Win, read.RoomId, read.Seconds, read.BestScore, read.RunScore), Is.EqualTo((false, Room, 172, 2500, 1000)));
    }

    [Test]
    public void DungeonSearchNotices() {
        ByteReader helper = Wire(DungeonHelpPacket.Helper(7, "Leader", 11, Leader, Room, 3), Inbound.DungeonHelp);
        Assert.That(DungeonHelpMessage.Read(helper), Is.EqualTo(new DungeonHelpHelper(7, "Leader", 11, Leader, Room, 3)));
        AtEnd(helper);

        ByteReader member = Wire(DungeonHelpPacket.Member(1, 2, 7, "Leader", 11, Leader, Room, 3), Inbound.DungeonHelp);
        Assert.That(DungeonHelpMessage.Read(member), Is.EqualTo(new DungeonHelpMember(1, 2, 7, "Leader", 11, Leader, Room, 3)));
        AtEnd(member);

        ByteReader error = Wire(DungeonMatchPacket.Error((Maple2.Model.Error.DungeonMatchError) 2, 6, "Party"), Inbound.DungeonMatch);
        Assert.That(Ms2.Net.Packets.DungeonMatchError.Read(error), Is.EqualTo(new Ms2.Net.Packets.DungeonMatchError(2, 6, "Party")));
        AtEnd(error);

        ByteReader waiting = Wire(DungeonWaitingPacket.Set(Room, 5), Inbound.DungeonWaiting);
        Assert.That(DungeonWaiting.Read(waiting), Is.EqualTo(new DungeonWaiting(Room, 5)));
        AtEnd(waiting);
    }

    // id and score, then what the mission's type has: two times, nothing, or the counter. Every recorded one fits.
    [Test]
    public void DungeonMissions() {
        static DungeonMission Mission(int id, DungeonMissionType type) => new(new DungeonMissionMetadata(id, type, [], 600, 300, 3, true));
        DungeonMission time = Mission(1, DungeonMissionType.PlayTime);
        time.ScorePlayTime(700, 0x11, 0x12);
        DungeonMission deaths = Mission(3, DungeonMissionType.DeathCount);
        deaths.AddDeath();
        byte[] body = Body(DungeonMissionPacket.Load(new Dictionary<int, DungeonMission> {
            [1] = time, [2] = Mission(2, DungeonMissionType.LimitUserCount), [3] = deaths,
        }), 0x102);

        var expected = new ByteWriter();
        expected.WriteByte(0);
        expected.WriteInt(3);
        expected.WriteInt(1);
        expected.WriteShort(300);
        expected.WriteLong(0x11);
        expected.WriteLong(0x12);
        expected.WriteInt(2);
        expected.WriteShort(300);
        expected.WriteInt(3);
        expected.WriteShort(200);
        expected.WriteShort(1);
        Assert.That(Convert.ToHexString(body), Is.EqualTo(Convert.ToHexString(expected.ToArray())));
    }

    // A counted mission again, the room's end and the give-up: the numbers of the modes and what each has after it.
    [Test]
    public void DungeonMissionModes() {
        var deaths = new DungeonMission(new DungeonMissionMetadata(3, DungeonMissionType.DeathCount, [], 600, 300, 3, true));
        deaths.AddDeath();
        const string counted = "01000000" + "03000000" + "C800" + "0100";
        Assert.Multiple(() => {
            Assert.That(Convert.ToHexString(Body(DungeonMissionPacket.Update(deaths), 0x102)), Is.EqualTo("01" + counted));
            Assert.That(Convert.ToHexString(Body(DungeonMissionPacket.Sync(new Dictionary<int, DungeonMission> { [3] = deaths }), 0x102)),
                Is.EqualTo("02" + counted));
            Assert.That(Convert.ToHexString(Body(DungeonMissionPacket.Stage(1), 0x102)), Is.EqualTo("0301"));
            Assert.That(Convert.ToHexString(Body(DungeonMissionPacket.SetAbandon(true), 0x102)), Is.EqualTo("0401"));
            Assert.That(Convert.ToHexString(Body(DungeonMissionPacket.GiveUp(), 0x102)), Is.EqualTo("05"));
        });
    }

    [Test]
    public void MiniGameResultWindow() {
        var record = new MiniGameUserRecord(1) { MinRound = 1, TotalRounds = 5, ShowResult = true, ClearedRounds = 3 };
        record.Rewards[DungeonRewardType.Meso] = 5000;
        record.Rewards[DungeonRewardType.Exp] = 6000;
        record.RewardItems.Add(new RewardItem(GearId, 4, 2));

        ByteReader reader = Wire(RewardPacket.MiniGame(record), Inbound.DungeonReward);
        ReadReward read = ReadReward.Read(reader);
        AtEnd(reader);
        Assert.Multiple(() => {
            Assert.That((read.Mode, read.Round, read.Stage), Is.EqualTo(((byte) 1, 3, 5)));
            Assert.That((read.Main.GetMeso(), read.Main.GetExp()), Is.EqualTo((5000L, 6000L)));
            Assert.That(read.Main.Items.Select(item => (item.ItemId, item.Count, item.Rank)), Is.EqualTo(new[] { (GearId, 2, 4) }));
        });
    }

    // The closed result asks to leave the room. Outside a dungeon it moves nobody.
    [Test]
    public void DungeonResultClosed() {
        (TestGameSession test, _) = DungeonWindow();
        ByteReader reader = Request(new DungeonRewardCloseRequest(), RecvOp.DungeonReward);
        new DungeonRewardHandler().Handle(test.Session, reader);
        AtEnd(reader);
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(test.Session.State, Is.EqualTo(SessionState.Connected));
    }

    private static (TestGameSession Test, DungeonRoomHandler Handler) DungeonWindow(DungeonExtraRewardTicket? ticket = null) {
        var test = new TestGameSession();
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> {
            [Room] = TestGameSession.DungeonRoom(Room, 50000016) with { HelperRequireClearCount = 5, Level = 50, ExtraRewardTicket = ticket },
        }));
        test.Start().State = SessionState.Connected;
        test.Session.Party = new PartyManager(test.World, test.Session);
        test.Session.Dungeon.Records = new Dictionary<int, DungeonRecord> { [Room] = new(Room) { TotalClears = 5 } };
        test.TakeSent();
        return (test, new DungeonRoomHandler { TableMetadata = test.TableMetadata, World = test.World });
    }

    // The modes from 9 on are one higher in the global client: each reaches its own handler and is read to the end.
    [Test]
    public void DungeonWindowRequests() {
        (TestGameSession test, DungeonRoomHandler handler) = DungeonWindow();
        var recruits = new List<int>();
        test.World.PartyWorld = request => {
            recruits.Add(request.DungeonRecruit.Kind);
            return new PartyResponse();
        };
        void Send(IProfileOutPacket packet) {
            ByteReader reader = Request(packet, RecvOp.RoomDungeon);
            handler.Handle(test.Session, reader);
            AtEnd(reader);
        }

        Send(new RoomDungeonFavoriteRequest(Room, true));
        Assert.That(test.Session.Dungeon.Records[Room].Flag, Is.EqualTo(DungeonRecordFlag.Favorite));
        Send(new RoomDungeonFavoriteRequest(Room, false));
        // Read, but it changes nothing: the clears make a veteran for the global client.
        Send(new RoomDungeonChangeExpertRequest(Room));
        Assert.That(test.Session.Dungeon.Records[Room].Flag, Is.EqualTo(DungeonRecordFlag.None));
        Send(new RoomDungeonFindHelperRequest(Room));
        Send(new RoomDungeonFindMemberRequest(Room));
        Assert.That(recruits, Is.EqualTo(new[] { (int) DungeonRecruitKind.Helper, (int) DungeonRecruitKind.Member }));
        Send(new RoomDungeonUnitedRewardResetRequest());
        foreach (byte lobby in new byte[] { 4, 12, 13, 14 }) {
            Send(new RoomDungeonLobbyRequest(lobby));
        }

        ByteReader enter = Request(new RoomDungeonEntryRequest(99999999, true, 3, true), RecvOp.RoomDungeon);
        handler.Handle(test.Session, enter);
        AtEnd(enter);
        ByteReader leave = Request(new RoomDungeonLeaveRequest(), RecvOp.RoomDungeon);
        handler.Handle(test.Session, leave);
        AtEnd(leave);
    }

    // The bought reward count: the client names the coupon item it saw, the server takes the tickets of the room's own
    // tag. A made up item changes nothing.
    [Test]
    public void DungeonExtraRewardRequest() {
        (TestGameSession test, DungeonRoomHandler handler) = DungeonWindow(new DungeonExtraRewardTicket(1, 1, ItemTag.FreeChannelChatCoupon, 0, 3, [1, 2, 3], false));
        ByteReader reader = Request(new RoomDungeonUseExtraRewardRequest(Room, 0x7777), RecvOp.RoomDungeon);
        Assert.That(reader.Available, Is.EqualTo(1 + sizeof(int) + sizeof(long)));
        handler.Handle(test.Session, reader);
        AtEnd(reader);
        RoomDungeonReply reply = DungeonReplies(test).Single();
        Assert.That((reply.Kind, reply.Error), Is.EqualTo((RoomDungeonKind.Error, (int) DungeonRoomError.s_dungeonRoom_lack_extra_ticket)));
        Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.Zero);
    }

    // Mode 9 is the yes of a box this server never opens (no room names an item that pays): nothing is given or taken.
    [Test]
    public void DungeonPaidRewardIsClosed() {
        (TestGameSession test, DungeonRoomHandler handler) = DungeonWindow();
        handler.Handle(test.Session, TestGameSession.Packet(writer => writer.WriteByte(9)));
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(test.Session.State, Is.EqualTo(SessionState.Connected));
    }

    private static IEnumerable<RoomDungeonReply> DungeonReplies(TestGameSession test) => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon)
        .Select(packet => {
            byte[] sent = WireNumbers.ForGms2(packet)!;
            return RoomDungeonReply.Read(new ByteReader(sent, sizeof(ushort)), Client);
        }).ToArray();
}
