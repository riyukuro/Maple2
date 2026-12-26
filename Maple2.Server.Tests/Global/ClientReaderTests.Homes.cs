using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;

namespace Maple2.Server.Tests.Global;

// The packets of homes, events and life skills.
public partial class ClientReaderTests {
    private static InteractCube HomeCube(sbyte x, InteractCubeControlType type, InteractCubeState state = InteractCubeState.Available) =>
        new(new Vector3B(x, (sbyte) 0, (sbyte) 0), new FunctionCubeMetadata(50400000 + x, 0, ConfigurableCubeType.None, state, type, [], 0, null));

    private static FunctionCubeReply ReadCube(ByteWriter packet) {
        ByteReader reader = Wire(packet, Inbound.FunctionCube);
        FunctionCubeReply read = FunctionCubeReply.Read(reader, Client);
        AtEnd(reader);
        return read;
    }

    [Test]
    public void FunctionCubeReplies() {
        InteractCube cube = HomeCube(1, InteractCubeControlType.Farming);

        FunctionCubeReply update = ReadCube(FunctionCubePacket.UpdateFunctionCube(cube));
        FunctionCubeReply use = ReadCube(FunctionCubePacket.UseFurniture(77, cube));
        FunctionCubeReply success = ReadCube(FunctionCubePacket.SuccessLifeSkill(77, cube, 2));
        FunctionCubeReply fail = ReadCube(FunctionCubePacket.FailLifeSkill(77, cube));
        FunctionCubeReply fed = ReadCube(FunctionCubePacket.Feed(77, cube, 1700000000, [501], [601, 602]));
        FunctionCubeReply act = ReadCube(FunctionCubePacket.Feed(77, cube, 1700000000, [501], [], notice: false));
        FunctionCubeReply error = ReadCube(FunctionCubePacket.NurturingError(77, cube, 4));

        Assert.Multiple(() => {
            Assert.That((update.Kind, update.States.Single().Id, update.States.Single().State), Is.EqualTo((FunctionCubeKind.State, cube.Id, (int) cube.State)));
            Assert.That((use.Kind, use.Owner, use.CubeId), Is.EqualTo((FunctionCubeKind.Use, 77L, cube.Id)));
            Assert.That((success.Kind, success.Owner, success.CubeId, success.Count), Is.EqualTo((FunctionCubeKind.LifeSkillSuccess, 77L, cube.Id, 2)));
            Assert.That((fail.Kind, fail.Owner, fail.CubeId), Is.EqualTo((FunctionCubeKind.LifeSkillFail, 77L, cube.Id)));
            Assert.That((fed.Kind, fed.CubeId, fed.Records.MarkTime), Is.EqualTo((FunctionCubeKind.NurtureDone, cube.Id, 1700000000L)));
            Assert.That(fed.Records.Eaten, Is.EqualTo(new[] { 501L }));
            Assert.That(fed.Records.Played, Is.EqualTo(new[] { 601L, 602L }));
            Assert.That(act.Kind, Is.EqualTo(FunctionCubeKind.NurtureUpdate));
            Assert.That((error.Kind, error.CubeId, error.Error), Is.EqualTo((FunctionCubeKind.NurtureError, cube.Id, 4)));
        });
    }

    private static MapleopolyMessage ReadBoard(ByteWriter packet) {
        ByteReader reader = Wire(packet, Inbound.Mapleopoly);
        MapleopolyMessage read = MapleopolyMessage.Read(reader, Client);
        AtEnd(reader);
        return read;
    }

    private static readonly ItemComponent NoItem = new(0, 0, 0, ItemTag.None);
    private static readonly BlueMarble.Slot[] Board = [
        new(BlueMarbleSlotType.Start, 0, NoItem),
        new(BlueMarbleSlotType.Item, 0, new ItemComponent(20000027, -1, 3, ItemTag.None)),
        new(BlueMarbleSlotType.Forward, 2, NoItem),
        new(BlueMarbleSlotType.Paradise, 0, new ItemComponent(20000028, 4, 1, ItemTag.None)),
    ];

    // A tile's reward is apart from its number, and an item tile is kind 0.
    [Test]
    public void MapleopolyBoardRollAndResult() {
        MapleopolyMessage board = ReadBoard(MapleopolyPacket.Load(Board, 30000100, 29, 1, 2));
        MapleopolyMessage roll = ReadBoard(MapleopolyPacket.Roll(31, 4, 3, 1));
        MapleopolyMessage item = ReadBoard(MapleopolyPacket.Result(Board[1], 31, 1));
        MapleopolyMessage walk = ReadBoard(MapleopolyPacket.Result(Board[2], 33, 0));
        MapleopolyMessage error = ReadBoard(MapleopolyPacket.Error(Maple2.Model.Error.MapleopolyError.s_bluemarble_result_dice_not_complete));

        Assert.Multiple(() => {
            Assert.That((board.Position, board.FreeDice, board.ConsumeItemId, board.ConsumeItemCount), Is.EqualTo((29, 1, 30000100, 2)));
            Assert.That(board.Cells.Select(cell => (cell.Kind, cell.Arg, cell.ItemId, cell.Rarity, cell.Count)), Is.EqualTo(new[] {
                ((short) 6, 0, 0, (byte) 0, 0),
                ((short) 0, 0, 20000027, (byte) 1, 3),
                ((short) 3, 2, 0, (byte) 0, 0),
                ((short) 9, 0, 20000028, (byte) 4, 1),
            }));
            Assert.That((roll.Position, roll.Dice1, roll.Dice2, roll.FreeDice), Is.EqualTo((31, 4, 3, 1)));
            Assert.That((item.Action, item.Position, item.FreeDice, item.ItemId, item.Rarity, item.ItemCount), Is.EqualTo((0, 31, 1, 20000027, (byte) 1, 3)));
            Assert.That((walk.Action, walk.Arg, walk.Position, walk.FreeDice, walk.ItemId), Is.EqualTo((3, 2, 33, 0, 0)));
            Assert.That(error.Result, Is.EqualTo(5));
        });
    }

    // A board of the global table has its rewards but no tile: nothing can be rolled, and no ticket is taken.
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    public void MapleopolyBoardWithoutTiles_IsRefused(byte mode) {
        var test = new TestGameSession();
        test.AddEvent(7001, GameEventType.BlueMarble, new BlueMarble(new ItemComponent(30000100, -1, 1, ItemTag.None), [], []));
        GameSession session = test.Start();
        test.TakeSent();

        new MapleopolyHandler { ItemMetadata = null! }.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(mode)));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.TakeSent().Select(packet => TestGameSession.Op(packet)), Is.EqualTo(new[] { SendOp.Mapleopoly }));
    }

    private static GameEvent Event(int id, GameEventType type, GameEventData? data, string value4 = "") => new(new GameEventMetadata(id, type,
        DateTime.Now.AddDays(-3), DateTime.Now.AddDays(30), TimeSpan.Zero, TimeSpan.Zero, [], data!, "1,59,170,200", "2,1,0.25,1", "", value4));

    private static GameEventMessage ReadEvents(params GameEvent[] events) {
        ByteReader reader = Wire(GameEventPacket.Load(events), Inbound.GameEvent);
        GameEventMessage read = GameEventMessage.Read(reader, gms2: true);
        AtEnd(reader);
        return read;
    }

    // The rows have the Korean columns; the client gets its three lists of one length, without an ability it has no room for.
    [Test]
    public void HotTimeHasThreeLists() {
        GameEventMessage read = ReadEvents(Event(7001, GameEventType.SAHotTime, new SAHotTime([
            new SAHotTimeBonus((SpecialAttribute) 1, 2, IsRate: false),
            new SAHotTimeBonus((SpecialAttribute) 59, 1000),
            new SAHotTimeBonus((SpecialAttribute) 170, 250),
            new SAHotTimeBonus((SpecialAttribute) 200, 1000),
        ]), "tip"));

        SpecialAbilityHotTimeEvent hotTime = read.HotTimes.Single();
        Assert.That((hotTime.Id, hotTime.Ids, hotTime.Values, hotTime.Flats, hotTime.Text), Is.EqualTo((7001, "1,59,170", "0,1,0.25", "2,0,0", "tip")));
    }

    // An event the client has no class for ends its reading of the list, so none of them is sent.
    [Test]
    public void EventsTheClientLacks_AreNotSent() {
        GameEvent[] lacking = [
            Event(1, GameEventType.GuildEventFund, null),
            Event(2, GameEventType.SaleLapenshardUpgradeRGB, null),
        ];
        Assert.That(lacking.Any(entry => entry.SentToClient), Is.False);
        Assert.That(Event(3, GameEventType.SAHotTime, new SAHotTime([])).SentToClient, Is.True);
    }

    // The checker of the global client knows nine kinds: a record of kind 10 is neither sent nor blocks anything.
    [Test]
    public void AccountBlocksWithoutKindTen() {
        Maple2.Model.Game.AccountBlock Block(int kind) => new() { Id = kind, AccountId = 1001, Kind = kind, Reason = "spam", StartTime = 1_000, ExpiryTime = 5_000 };
        ByteReader reader = Wire(Maple2.Server.Game.Packets.AdminBlockPacket.Load([Block(2), Block(10), Block(9)]), Inbound.AdminBlock);
        var read = (Ms2.Net.Packets.AdminBlockPacket.Blocks) Ms2.Net.Packets.AdminBlockPacket.Read(reader);
        AtEnd(reader);

        Assert.That(read.Records.Select(record => (record.Id, record.Kind, record.Reason, record.Start, record.Expiry)),
            Is.EqualTo(new[] { (2L, 2, "spam", 1_000L, 5_000L), (9L, 9, "spam", 1_000L, 5_000L) }));
        Assert.That(AccountBlockRules.GmKind(10), Is.False);
        Assert.That(AccountBlockRules.BlocksAction(10, 6), Is.False);
    }

    // The client is told how many play bonuses it received, not which: they are taken in their order, each once.
    [Test]
    public void PcBangBonusesAreTakenInOrder() {
        PcBangTable table = PcBangTests.Kr;
        PcBangRecord today = PcBangRules.Today(null, DateTime.Now) with { PlayMs = PcBangRules.Rows(table).Max(PcBangRules.RequiredMs) };
        Assert.That(PcBangRules.CanClaim(table, today, 1, 1), Is.EqualTo(PcBangRules.ClaimError.NotReached));
        Assert.That(PcBangRules.CanClaim(table, today, 1, 0), Is.EqualTo(PcBangRules.ClaimError.None));

        today = PcBangRules.Claim(today, 0);
        Assert.That(PcBangRules.CanClaim(table, today, 1, 0), Is.EqualTo(PcBangRules.ClaimError.Claimed));
        Assert.That(PcBangRules.CanClaim(table, today, 1, 1), Is.EqualTo(PcBangRules.ClaimError.None));

        ByteReader reader = Wire(PcBangPacket.Played(1, PcBangRules.Claim(today, 1).Claimed), Inbound.PcBangBonus);
        PcBangBonus read = PcBangBonus.Read(reader, Client);
        AtEnd(reader);
        Assert.That((read.PlayedIndex, read.ReceivedBits), Is.EqualTo(((byte) 1, (byte) 0b11)));
    }

    // The client's home password has no last byte.
    [Test]
    public void HomePasswordIsStored() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        var handler = new RequestCubeHandler { TableMetadata = test.TableMetadata };
        ByteReader request = Request(new HouseSettingRequest(1, "123456", true), RecvOp.RequestCube);

        handler.Handle(session, request);

        Assert.That(request.Available, Is.Zero);
        Assert.That(session.Player.Value.Home.Passcode, Is.EqualTo("123456"));
    }

    private static FunctionCubeHandler CubeHandler(TestGameSession test) => new() {
        FunctionCubeMetadataStorage = test.Session.FunctionCubeMetadata,
        ServerTableMetadataStorage = test.ServerTableMetadata,
    };

    // The client's use takes a dialog cube, its close gives it back.
    [Test]
    public void FunctionCubeUseAndClose() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session, new SeatReleaseEcho());
        InteractCube cube = HomeCube(5, InteractCubeControlType.FunctionUI, InteractCubeState.InUse);
        test.AddFunctionCube(cube).Position = session.Player.Position;

        CubeHandler(test).Handle(session, Request(new FunctionCubeUseRequest(cube.Id), RecvOp.FunctionCube));
        Assert.That(cube.InteractingCharacterId, Is.EqualTo(session.CharacterId));

        CubeHandler(test).Handle(session, Request(new FunctionCubeStoreCloseRequest(cube.Id), RecvOp.FunctionCube));
        Assert.That(cube.InteractingCharacterId, Is.Zero);
        Assert.That(test.Errors, Is.Empty);
    }

    // The Korean start and end of a harvest are not in the global client: such a mode changes nothing.
    [TestCase(0)]
    [TestCase(5)]
    [TestCase(9)]
    public void FunctionCubeModeTheClientLacks_ChangesNothing(byte mode) {
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        InteractCube cube = HomeCube(5, InteractCubeControlType.FunctionUI, InteractCubeState.InUse);
        test.AddFunctionCube(cube).Position = session.Player.Position;
        test.TakeSent();

        CubeHandler(test).Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(mode);
            writer.WriteInt(1);
            writer.WriteUnicodeString(cube.Id);
            writer.WriteByte(1);
        }));

        Assert.That(cube.InteractingCharacterId, Is.Zero);
        Assert.That(session.CubeStarted, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The client names a harvested cube only at the end, so the server tests the reach there: a cube in reach gives its
    // harvest without a begin, one across the map gives nothing.
    [TestCase(0f, true)]
    [TestCase(1000f, false)]
    public void HarvestNeedsNoBeginButItsReach(float distance, bool gives) {
        const int recipe = 9;
        const int reward = 30000101;
        var test = new TestGameSession();
        test.Register(TestGameSession.Metadata(reward));
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [recipe] = new(recipe, MasteryType.Farming, NoRewardExp: true, RequiredMastery: 0, RequiredMeso: 0, RequiredQuests: [], RequiredLevel: 0,
                RewardExp: 0, RewardMastery: 10, HighRateLimitCount: 5, NormalRateLimitCount: 10, RequiredItems: [], HabitatMapId: [],
                RewardItems: [new ItemComponent(reward, 1, 1, ItemTag.None)]),
        }));
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
        test.SetTable(new MasteryDifferentialFactorTable(new Dictionary<int, MasteryDifferentialFactorTable.Entry> { [0] = new(0, 10000) }));
        GameSession session = test.Start();
        test.EnterHome();
        test.SetGatheringCounts();
        test.SetServerTable(new ConstantsTable(MasteryObjectInteractionDistance: 150));
        var cube = new InteractCube(new Vector3B(1, 2, 3), new FunctionCubeMetadata(5, recipe, ConfigurableCubeType.None,
            InteractCubeState.Available, InteractCubeControlType.Farming, [], 0, null));
        test.AddFunctionCube(cube).Position = session.Player.Position + new Vector3(distance, 0, 0);
        test.TakeSent();

        CubeHandler(test).Handle(session, Request(new FunctionCubeUseRequest(cube.Id), RecvOp.FunctionCube));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.FieldAddItem), Is.EqualTo(gives));
        Assert.That(session.Config.GatheringCounts.ContainsKey(recipe), Is.EqualTo(gives));
    }

    // The global client counts breeding and farming in another player's home apart and with a fifth of the limits (5 and
    // 10 are 1 and 2 there: two gathers, then none); mining there is counted and limited as in the open.
    [TestCase(MasteryType.Farming, 0, 9, 10)]
    [TestCase(MasteryType.Farming, 77, -9, 2)]
    [TestCase(MasteryType.Breeding, 77, -9, 2)]
    [TestCase(MasteryType.Mining, 77, 9, 10)]
    public void GathersInOtherHomesAreCountedApart(MasteryType type, long owner, int key, int left) {
        var recipe = new MasteryRecipeTable.Entry(9, type, NoRewardExp: true, RequiredMastery: 0, RequiredMeso: 0, RequiredQuests: [], RequiredLevel: 0,
            RewardExp: 0, RewardMastery: 0, HighRateLimitCount: 5, NormalRateLimitCount: 10, RequiredItems: [], HabitatMapId: [], RewardItems: []);
        var test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome(owner);
        test.SetGatheringCounts();

        Assert.That(session.Mastery.GathersLeft(recipe, 100), Is.EqualTo(left));
        session.Mastery.Gather(recipe, default, default);

        Assert.That(session.Config.GatheringCounts, Is.EqualTo(new Dictionary<int, int> { [key] = 1 }));
        Assert.That(session.Mastery.GathersLeft(recipe, 100), Is.EqualTo(left - 1));
    }

    // calcGatheringObjectgSuccessProp of the global client's script (factor 0.3, no max count case), run at the same limits.
    [TestCase(7, 8, 10, 1, 100f)]
    [TestCase(10, 8, 10, 1, 77.837f)]
    [TestCase(12, 8, 10, 1, 11.349f)]
    [TestCase(13, 8, 10, 1, 0f)]
    [TestCase(20, 14, 17, 1, 40.015f)]
    [TestCase(21, 14, 17, 1, 18.354f)]
    [TestCase(22, 14, 17, 1, 0f)]
    [TestCase(3, 14, 17, 0, 95.564f)]
    [TestCase(4, 14, 17, 0, 0f)]
    [TestCase(7, 23, 33, 0, 11.349f)]
    public void GatherChanceOfTheClientScript(int count, int high, int normal, int home, float expected) {
        Assert.That(Server.Game.LuaFunctions.Lua.CalcGatheringObjectSuccessRate(count, high, normal, home), Is.EqualTo(expected).Within(0.005f));
    }

    // The gathers of a recipe a day in recorded play on the global servers: each count stops where the chance ends, for
    // the own crops and all gathering in the open, and for the crops and animals of others. Seven of the fifteen grades.
    [TestCase(8, 10, 13, 2)]
    [TestCase(12, 14, 19, 4)]
    [TestCase(28, 35, 45, 9)]
    [TestCase(41, 53, 67, 13)]
    [TestCase(49, 60, 79, 16)]
    [TestCase(66, 81, 106, 21)]
    [TestCase(88, 100, 138, 27)]
    public void GathersADayAsRecorded(int high, int normal, int own, int others) {
        int Gathers(int home) => Enumerable.Range(0, 1000).First(count => Server.Game.LuaFunctions.Lua.CalcGatheringObjectSuccessRate(count, high, normal, home) <= 0);
        Assert.That((Gathers(1), Gathers(0)), Is.EqualTo((own, others)));
    }
}
