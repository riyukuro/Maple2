using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Ms2.Net.Packets;
using Ms2.Net.Wire;

namespace Maple2.Server.Tests.Global;

// The requests of the life skills, events and homes, written by the global client's library and handed to their handlers.
public partial class ClientReaderTests {
    // A request that both clients write alike.
    private static ByteReader Request(IOutPacket packet, RecvOp op) {
        var writer = new ByteWriter();
        writer.Write<ushort>(Client.Number(packet.Op));
        packet.Write(writer);
        byte[] bytes = writer.ToArray();
        WireNumbers.ReadGms2(bytes, bytes.Length);
        Assert.That((RecvOp) BitConverter.ToUInt16(bytes), Is.EqualTo(op));
        return new ByteReader(bytes, sizeof(ushort));
    }

    // A composed score as the client's writer streams it: length, instrument, title and the text.
    private static byte[] Score() {
        var writer = new ByteWriter();
        writer.WriteInt(120);
        writer.WriteInt(1);
        writer.WriteUnicodeString("title");
        writer.WriteString("MML@t120cdefg;");
        return writer.ToArray();
    }

    private static readonly CubeItemInfo CubeItem = new() { ItemId = 50100001, InstanceId = 77, Count = 1 };
    private const int CellKey = 0x00030201; // x 1, y 2, z 3

    private delegate PacketHandler<GameSession> MakeHandler(TestGameSession test);

    private static PacketHandler<GameSession> Fishing(TestGameSession test) => new FishingHandler();
    private static PacketHandler<GameSession> Instrument(TestGameSession test) => new InstrumentHandler { TableMetadata = test.TableMetadata, BanWordStorage = null! };
    private static PacketHandler<GameSession> Mastery(TestGameSession test) => new MasteryHandler { ItemMetadata = test.Session.ItemMetadata, TableMetadata = test.TableMetadata };
    private static PacketHandler<GameSession> Attendance(TestGameSession test) => new AttendanceHandler { ItemMetadata = test.Session.ItemMetadata };
    private static PacketHandler<GameSession> Maids(TestGameSession test) => new MaidHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = null! };
    private static PacketHandler<GameSession> MaidCraft(TestGameSession test) => new MaidCraftItemHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata };
    private static PacketHandler<GameSession> Events(TestGameSession test) => new EventRewardHandler();
    private static PacketHandler<GameSession> Games(TestGameSession test) => new MicrogameHandler();
    private static PacketHandler<GameSession> Actions(TestGameSession test) => new HomeActionHandler();
    private static PacketHandler<GameSession> Cubes(TestGameSession test) => new RequestCubeHandler { TableMetadata = test.TableMetadata };
    private static PacketHandler<GameSession> Bank(TestGameSession test) => new HomeBankHandler { ServerTableMetadata = test.ServerTableMetadata };
    private static PacketHandler<GameSession> Doctor(TestGameSession test) => new HomeDoctorHandler { ServerTableMetadata = test.ServerTableMetadata };
    private static PacketHandler<GameSession> Homes(TestGameSession test) => new HomeHandler { MapMetadataStorage = test.MapMetadata, World = test.World };

    private static readonly (IOutPacket Packet, MakeHandler Handler)[] LifeRequests = [
        (FishingRequest.Cast(901), Fishing), (FishingRequest.Stop(), Fishing),
        (FishingRequest.FailMinigame(), Fishing),
        (PlayInstrumentRequest.Start(901), Instrument), (PlayInstrumentRequest.StopSolo(), Instrument),
        (PlayInstrumentRequest.PlayScore(901, 902), Instrument), (PlayInstrumentRequest.StopPerform(), Instrument),
        (PlayInstrumentRequest.PlayEnsemble(901, 902), Instrument), (PlayInstrumentRequest.StopEnsemble(), Instrument),
        (PlayInstrumentRequest.Compose([.. BitConverter.GetBytes(902L), .. Score()]), Instrument), (PlayInstrumentRequest.ScoreText(902), Instrument),
        (new MasteryRewardRequest(101), Mastery), (new MasteryCraftRequest(102), Mastery),
        (new AttendanceTimeRequest(), Attendance), (new AttendanceInitRequest(), Attendance), (new AttendanceWindowOpened(), Attendance),
        (new AttendanceMeratPay(), Attendance), (new AttendanceEarlyParticipation(11, 903), Attendance), (new AttendanceSelectEvent(11), Attendance),
        (new MaidProfileRequest(904, 5, new Ms2.Net.Packets.MaidProfile(Title: "title", Name: "name", BelongTo: "home")), Maids), (new MaidExpiryDebugRequest(904, 60, 1), Maids),
        (new MaidCraftRequest(4, 12, 904), MaidCraft), (new MaidCraftIdRequest(6, 904), MaidCraft), (new MaidCraftIdRequest(7, 904), MaidCraft),
        (new MaidCraftIdRequest(10, 904), MaidCraft),
    ];

    private static readonly (IOutPacket Packet, MakeHandler Handler)[] EventRequests = [
        (new StampRewardRequest(3, true), Events), (new StampCompleteRewardRequest(), Events), (new EventRewardBoxRequest(), Events),
        (new TimeRunFinalRewardRequest(), Events), (new TimeRunRewardRequest(4), Events), (new GalleryCardOpenRequest(2), Events),
        (new GalleryQuestRewardRequest(2), Events), (new GalleryBoardRewardRequest(), Events), (new SnowmanDailyRewardRequest(1), Events),
        (new SnowmanAccumRewardRequest(1), Events), (new BurningLevelupRewardRequest(11), Events), (new CollectItemGroupRewardRequest(11), Events),
        (new BingoOpenRequest(), Events), (new BingoRewardRequest(1), Events),
        (new RpsOpenBannerRequest(), Games), (new RpsChallenge(905), Games), (new RpsAccept(905), Games), (new RpsDecline(905), Games),
        (new RpsCancelWaiting(905), Games), (new RpsRefuse(905), Games), (new RpsPlayCard(1), Games), (new RpsRewardRequest(1), Games),
        (new DanceOpenBanner(11), Games), (new DanceChallenge(11, 905), Games), (new DanceAccept(11, 905), Games), (new DanceDecline(11, 905), Games),
        (new DanceCancelWaiting(11, 905), Games), (new DanceRefuse(11, 905), Games), (new DanceSelect(11, 1, 2), Games), (new DanceClaimReward(11, 1), Games),
    ];

    private static readonly (IOutPacket Packet, MakeHandler Handler)[] HomeRequests = [
        (new HomeActionCubeRequest(CellKey), Actions), (new HomeActionCubeNoticeSet(CellKey, "notice", 2), Actions),
        (new HomeActionPortalSet(CellKey, "door", 1, 2, "target"), Actions), (new HomeActionVisitorRequest(1, "visitor"), Actions),
        (new HomeActionBallHitRequest(8, 1, 2, 3, 4, 5, 6), Actions), (new HomeActionPvpControlRequest(1, 1, 1, 1, 1, 1), Actions),
        (new SurveyVote(1, 2, 3), Actions), (new UgcOxCreateRequest(1000, 10, 20), Actions), (new UgcOxMoveRequest(1, 2), Actions),
        (new HomeBankRequest(1), Bank), (new HomeDoctorRequest(), Doctor),
        (new HomeInviteRequest("friend"), Homes), (new HomeInviteAnswer("friend", 2), Homes),
        (new CubeCraftModeRequest(1), Cubes), (new CubeCraftItemRequest(CubeItem), Cubes), (new HomeContractRequest(9, 0), Cubes),
        (new UgcSignRequest(5, 9, 1), Cubes), (new HomeForfeitRequest(), Cubes), (new HomeExtendRequest(), Cubes),
        (new CubePlaceRequest(CellKey, CubeItem, 90), Cubes), (new CubePlaceRequest(CellKey, CubeItem, 90, 0xf), Cubes),
        (new CubeAttachRequest(CellKey, CubeItem, 90, 2), Cubes), (new CubeRemoveRequest(CellKey), Cubes), (new CubeRotateRequest(CellKey), Cubes),
        (new WeaponPullRequest(CellKey), Cubes), (new HeldItemReleaseRequest(), Cubes), (new HomeNameRequest("name"), Cubes),
        (new HomeVoteRequest(), Cubes), (new HomeMessageRequest("welcome"), Cubes), (new HomeSummonRequest("4_123", "friend"), Cubes),
        (new HomeDemolishRequest(), Cubes), (new HomeDesignBillRequest(1), Cubes), (new HousingRewardRequest(), Cubes),
        (new HousingGradeRewardRequest(2), Cubes), (new HomeOptionRowSwitchRequest(1, true), Cubes), (new HomeOptionRowLevelRequest(1, 1), Cubes),
        (new HomeDesignSaveRequest(1, "layout"), Cubes), (new HomeDesignLoadDirectRequest(1), Cubes), (new HomeKickUsersRequest(), Cubes),
        (new HomeInsideOptionRequest(0x33, 1), Cubes), (new HomeInsideOptionRequest(0x34, 1), Cubes), (new HomeInsideOptionRequest(0x36, 1), Cubes),
        (new HomeBudgetRequest(1000, 20), Cubes), (new FurnishingRightsRequest("friend"), Cubes), (new HomeHelperRemoveRequest("friend"), Cubes),
        (new HomeBlueprintSaveRequest(1, "plan"), Cubes), (new HomeBlueprintLoadRequest(1), Cubes), (new BlueprintBillAskRequest(906), Cubes),
        (new BlueprintBuyRequest(906), Cubes), (new BlueprintPreviewRequest(906), Cubes),
    ];

    private static IEnumerable<TestCaseData> AllRequests() =>
        LifeRequests.Concat(EventRequests).Concat(HomeRequests).Select((entry, index) => new TestCaseData(entry.Packet, index).SetArgDisplayNames(entry.Packet.GetType().Name, $"{index}"));

    // The handler takes what the client wrote to its last byte: a request that names nothing the character has changes
    // nothing and raises nothing. The character stands in its own home, whose rights are all its own.
    [TestCaseSource(nameof(AllRequests))]
    public void RequestIsReadToItsEnd(object packet, int index) {
        (IOutPacket request, MakeHandler make) = LifeRequests.Concat(EventRequests).Concat(HomeRequests).ElementAt(index);
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        PacketHandler<GameSession> handler = make(test);
        ByteReader reader = Request(request, handler.OpCode);

        try {
            handler.Handle(session, reader);
        } catch (Exception ex) when (reader.Available == 0 && ex is NullReferenceException or ArgumentNullException) {
            // The test session has no fishing, game or quiz event managers: they are reached after the last read, and
            // their work has its own tests.
        }

        Assert.Multiple(() => {
            Assert.That(reader.Available, Is.Zero);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Only a character that fishes has these read.
    [Test]
    public void FishingRequestValues() {
        ByteReader caught = Request(FishingRequest.Catch(true), RecvOp.Fishing);
        ByteReader start = Request(FishingRequest.Start(CellKey), RecvOp.Fishing);

        Assert.Multiple(() => {
            Assert.That((caught.ReadByte(), caught.ReadBool(), caught.Available), Is.EqualTo(((byte) 8, true, 0)));
            Assert.That((start.ReadByte(), start.Read<Vector3B>(), start.Available), Is.EqualTo(((byte) 9, new Vector3B(1, 2, 3), 0)));
        });
    }

    // The model house of a first home: read only while the home has no name.
    [Test]
    public void FirstHomeRequestValues() {
        ByteReader reader = Request(new HomeWarpRequest(2), RecvOp.RequestHome);

        Assert.That((reader.ReadByte(), reader.ReadInt(), reader.Available), Is.EqualTo(((byte) 3, 2, 0)));
    }

    [Test]
    public void CubeRequestValues() {
        ByteReader reader = Request(new CubeAttachRequest(CellKey, CubeItem, 90, 2), RecvOp.RequestCube);

        Assert.That(reader.ReadByte(), Is.EqualTo((byte) 11));
        Assert.That(reader.Read<Vector3B>(), Is.EqualTo(new Vector3B(1, 2, 3)));
        var cube = new HeldCube();
        cube.ReadFrom(reader);
        Assert.That((cube.ItemId, cube.Id, cube.Template), Is.EqualTo((CubeItem.ItemId, CubeItem.InstanceId, (UgcItemLook?) null)));
        Assert.That((reader.ReadFloat(), reader.ReadByte(), reader.Available), Is.EqualTo((90f, (byte) 2, 0)));
    }

    [Test]
    public void HomeRequestsChangeTheHome() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        PacketHandler<GameSession> handler = Cubes(test);

        handler.Handle(session, Request(new HomeNameRequest("name"), RecvOp.RequestCube));
        handler.Handle(session, Request(new HomeMessageRequest("welcome"), RecvOp.RequestCube));
        handler.Handle(session, Request(new HomeInsideOptionRequest(0x33, 1), RecvOp.RequestCube));
        handler.Handle(session, Request(new HomeOptionRowSwitchRequest(1, true), RecvOp.RequestCube));
        handler.Handle(session, Request(new HomeOptionRowLevelRequest(1, 1), RecvOp.RequestCube));

        Home home = session.Player.Value.Home;
        Assert.That((home.Indoor.Name, home.Message, (int) home.Background, (int) home.Permissions[(Maple2.Model.Enum.HomePermission) 1]), Is.EqualTo(("name", "welcome", 1, 1)));
        Assert.That(test.Errors, Is.Empty);
    }
}
