using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// FunctionCube 0x002E as the client writes it: mode 4 (StateHomemade::SendFunctionCubeMode4) is an i32 count and
// then (wstr cube id, u8) per cube, the farming and breeding cubes a gathering state begins on; mode 7 is the cube's
// id alone, sent when the dialog opened from the cube closes. The global client sends no begin (ClientReaderTests.Homes).
public class FunctionCubeBeginCloseTests {
    private const float Reach = 300;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FunctionCubeHandler handler = null!;

    private void Start() {
        test = new TestGameSession();
        test.Start();
        test.EnterHome();
        test.SetServerTable(new ConstantsTable(MasteryObjectInteractionDistance: (int) Reach));
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, new SeatReleaseEcho());
        handler = new FunctionCubeHandler {
            FunctionCubeMetadataStorage = session.FunctionCubeMetadata,
            ServerTableMetadataStorage = test.ServerTableMetadata,
        };
    }

    private FieldFunctionInteract Cube(sbyte x, InteractCubeControlType type, float distance = 0,
                                       InteractCubeState defaultState = InteractCubeState.Available,
                                       int[]? change = null, int changeTime = 0) {
        var cube = new InteractCube(new Vector3B(x, (sbyte) 0, (sbyte) 0), new FunctionCubeMetadata(50400000 + x, 0, ConfigurableCubeType.None,
            defaultState, type, change ?? [], changeTime, null));
        FieldFunctionInteract interact = test.AddFunctionCube(cube);
        interact.Position = session.Player.Position + new Vector3(distance, 0, 0);
        return interact;
    }

    private void Begin(params FieldFunctionInteract[] cubes) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteInt(cubes.Length);
            foreach (FieldFunctionInteract cube in cubes) {
                writer.WriteUnicodeString(cube.InteractCube.Id);
                writer.WriteByte(1);
            }
        }));
    }

    private void Close(string id) {
        handler.Handle(session, TestGameSession.CloseCube(id));
    }

    // The begin keeps the farming and breeding cubes in reach and drops the names of the last begin; a cube out of
    // reach, a cube of another kind and a name the field does not have are not kept.
    [Test]
    [KmsClientOnly]
    public void Begin_KeepsTheGatheringCubesInReach() {
        Start();
        FieldFunctionInteract farm = Cube(1, InteractCubeControlType.Farming);
        FieldFunctionInteract breed = Cube(2, InteractCubeControlType.Breeding, Reach - 10);
        FieldFunctionInteract far = Cube(3, InteractCubeControlType.Farming, Reach + 500);
        FieldFunctionInteract chair = Cube(4, InteractCubeControlType.None);
        session.CubeStarted.Add("4_old");

        Begin(farm, breed, far, chair);

        Assert.That(session.CubeStarted, Is.EquivalentTo(new[] { farm.InteractCube.Id, breed.InteractCube.Id }));
        Assert.That(test.Errors, Is.Empty);
    }

    // A count over the client's reach list (32) or below 0 is not read and changes nothing.
    [TestCase(-1)]
    [TestCase(33)]
    [KmsClientOnly]
    public void Begin_CountOutOfRange_IsDropped(int count) {
        Start();
        session.CubeStarted.Add("4_old");

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteInt(count);
        }));

        Assert.That(session.CubeStarted, Is.EquivalentTo(new[] { "4_old" }));
    }

    // The closer holds the cube in use: it goes back to its default state and nobody holds it. A FunctionUI cube has
    // DefaultState 1 in the data (all 19, e.g. the bank 60000001) and is held in state 2.
    [Test]
    public void Close_ByTheHolder_ReleasesTheCube() {
        Start();
        FieldFunctionInteract store = Cube(5, InteractCubeControlType.FunctionUI, defaultState: InteractCubeState.InUse);
        store.InteractCube.State = InteractCubeState.Available;
        store.InteractCube.InteractingCharacterId = session.CharacterId;

        Close(store.InteractCube.Id);

        Assert.That(store.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(store.InteractCube.InteractingCharacterId, Is.EqualTo(0));
        Assert.That(test.Errors, Is.Empty);
    }

    // Another player's cube in use, a switch (no dialog) and a name the field does not have are left as they are.
    [Test]
    public void Close_NotTheHolder_LeavesTheCube() {
        Start();
        FieldFunctionInteract store = Cube(6, InteractCubeControlType.FunctionUI, defaultState: InteractCubeState.InUse);
        store.InteractCube.State = InteractCubeState.Available;
        store.InteractCube.InteractingCharacterId = session.CharacterId + 1;
        FieldFunctionInteract lever = Cube(7, InteractCubeControlType.Switch);
        lever.InteractCube.State = InteractCubeState.InUse;
        lever.InteractCube.InteractingCharacterId = session.CharacterId;
        test.TakeSent();

        Close(store.InteractCube.Id);
        Close(lever.InteractCube.Id);
        Close("4_999");

        Assert.That(store.InteractCube.State, Is.EqualTo(InteractCubeState.Available));
        Assert.That(store.InteractCube.InteractingCharacterId, Is.EqualTo(session.CharacterId + 1));
        Assert.That(lever.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube), Is.Empty);
    }

    private void Use(FieldFunctionInteract cube) {
        handler.Handle(session, TestGameSession.UseCube(cube.InteractCube.Id));
    }

    // FunctionCube 6 (UseFurniture): u8 6, i64 character, wstr cube id, then the flag the client opens the dialog on.
    private static bool UseFlag(byte[] packet) => packet[2] == TestGameSession.CubeMode(6) && packet[^1] == 1;

    // A bank cube (FunctionUI, DefaultState 1) used by the action key goes to state 2, held by the user, and the use reply
    // has its flag set: the client opens the dialog only in state 2 (OpenSubKindDialog, FUN_14122e6d0,
    // functioncubeobject.cpp:464-467). Before, a cube in its default state 1 read as held by nobody refused every use.
    [Test]
    public void Use_OfAFunctionUiCube_TakesItToTheSecondState() {
        Start();
        FieldFunctionInteract store = Cube(8, InteractCubeControlType.FunctionUI, defaultState: InteractCubeState.InUse);
        test.TakeSent();

        Use(store);

        Assert.That(store.InteractCube.State, Is.EqualTo(InteractCubeState.Available));
        Assert.That(store.InteractCube.InteractingCharacterId, Is.EqualTo(session.CharacterId));
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube).ToList();
        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That(UseFlag(sent[1]), Is.True);
    }

    // Its close then gives it back: state 1, nobody holds it, and the use reply's flag is clear.
    [Test]
    public void Close_AfterTheUse_GivesTheCubeBack() {
        Start();
        FieldFunctionInteract store = Cube(9, InteractCubeControlType.FunctionUI, defaultState: InteractCubeState.InUse);
        Use(store);
        test.TakeSent();

        Close(store.InteractCube.Id);

        Assert.That(store.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(store.InteractCube.InteractingCharacterId, Is.EqualTo(0));
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube).ToList();
        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That(UseFlag(sent[1]), Is.False);
    }

    // A ride of the data (50600001-07) starts at 1: a use sits the player in state 2 with the flag set, the next use
    // gets them up to 1 with the flag clear. Taken to 1 it refused every use.
    [Test]
    public void ARideThatStartsAtOne_SeatsAndReleases() {
        Start();
        FieldFunctionInteract ride = Cube(12, InteractCubeControlType.Ride, defaultState: InteractCubeState.InUse);
        test.TakeSent();
        ride.Update(long.MaxValue);
        Assert.That(ride.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));

        Use(ride);
        Assert.That(ride.InteractCube.State, Is.EqualTo(InteractCubeState.Available));
        Assert.That(ride.InteractCube.InteractingCharacterId, Is.EqualTo(session.CharacterId));
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube).ToList();
        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That(UseFlag(sent[1]), Is.True);

        Use(ride);
        Assert.That(ride.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(ride.InteractCube.InteractingCharacterId, Is.EqualTo(0));
        sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube).ToList();
        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That(UseFlag(sent[1]), Is.False);
    }

    // OpenWeb 90000001 starts at 1 as well: a use goes through.
    [Test]
    public void AnOpenWebCubeThatStartsAtOne_TakesAUse() {
        Start();
        FieldFunctionInteract web = Cube(13, InteractCubeControlType.OpenWeb, defaultState: InteractCubeState.InUse);
        test.TakeSent();

        Use(web);

        Assert.That(web.InteractCube.State, Is.EqualTo(InteractCubeState.Available));
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.FunctionCube), Is.EqualTo(2));
    }

    // The jump, targeted jump and music inhibitors (50400078/79/80/93/94/95/126) are switches that start at 1 (Off_ is
    // the zero sequence, On_ the first): a use turns them to 0 and the next back to 1, however late the field updates.
    [Test]
    public void AnInhibitorThatStartsAtOne_TogglesOneZeroOne() {
        Start();
        FieldFunctionInteract inhibitor = Cube(14, InteractCubeControlType.Switch, defaultState: InteractCubeState.InUse);
        test.TakeSent();
        inhibitor.Update(long.MaxValue);
        Assert.That(inhibitor.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));

        Use(inhibitor);
        Assert.That(inhibitor.InteractCube.State, Is.EqualTo(InteractCubeState.None));
        inhibitor.Update(long.MaxValue);
        Assert.That(inhibitor.InteractCube.State, Is.EqualTo(InteractCubeState.None));

        Use(inhibitor);
        Assert.That(inhibitor.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.FunctionCube), Is.EqualTo(4));
    }

    // A switch has no holder: a use leaves InteractingCharacterId at 0, and a switch another player turned on is turned
    // off by this one (a lamp a visitor lit stays lit for the owner until the field is disposed otherwise).
    [Test]
    public void ASwitch_OnePlayerTurnsItOn_AnotherTurnsItOff() {
        Start();
        FieldFunctionInteract lamp = Cube(15, InteractCubeControlType.Switch, defaultState: InteractCubeState.None);
        test.TakeSent();

        Use(lamp);
        Assert.That(lamp.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(lamp.InteractCube.InteractingCharacterId, Is.EqualTo(0));

        // Nobody holds it, so any player's next use passes the holder check, whoever turned it on: the use of a player
        // that is not the one in InteractingCharacterId (a holder left by an older state) turns it off too.
        lamp.InteractCube.InteractingCharacterId = session.CharacterId + 1;
        Use(lamp);

        Assert.That(lamp.InteractCube.State, Is.EqualTo(InteractCubeState.None));
        Assert.That(lamp.InteractCube.InteractingCharacterId, Is.EqualTo(0));
    }

    // A seat (default 0) is still taken to 1 with the flag set.
    [Test]
    public void Use_OfASeat_TakesItToOne() {
        Start();
        FieldFunctionInteract seat = Cube(10, InteractCubeControlType.Ride, defaultState: InteractCubeState.None);
        test.TakeSent();

        Use(seat);

        Assert.That(seat.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube).ToList();
        Assert.That(sent, Has.Count.EqualTo(2));
        Assert.That(UseFlag(sent[1]), Is.True);
    }

    // A placed bank cube stays in its default state 1 on the field's updates, and its use then opens the dialog.
    [Test]
    public void Update_LeavesAFunctionUiCubeInItsDefaultState() {
        Start();
        FieldFunctionInteract store = Cube(11, InteractCubeControlType.FunctionUI, defaultState: InteractCubeState.InUse);
        store.InteractCube.State = InteractCubeState.InUse;
        test.TakeSent();

        store.Update(long.MaxValue);

        Assert.That(store.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube), Is.Empty);

        Use(store);

        Assert.That(store.InteractCube.State, Is.EqualTo(InteractCubeState.Available));
        Assert.That(store.InteractCube.InteractingCharacterId, Is.EqualTo(session.CharacterId));
    }

    // A placed door (a switch of default state 0 with no AutoStateChange) used from the action key goes to 1 and stays
    // there on the field's updates, however late; its next use closes it. The official server sends one update per use.
    [Test]
    public void ADoorUse_StaysOpenOnTheFieldsUpdates_UntilItIsUsedAgain() {
        Start();
        FieldFunctionInteract door = Cube(5, InteractCubeControlType.Switch, defaultState: InteractCubeState.None);
        test.TakeSent();

        Use(door);
        Assert.That(door.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        test.TakeSent();

        door.Update(long.MaxValue);
        Assert.That(door.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.FunctionCube), Is.Empty);

        Use(door);
        Assert.That(door.InteractCube.State, Is.EqualTo(InteractCubeState.None));
    }

    // A timed switch (1 to 0 over its time) used from the action key goes back to 0 once its time has passed.
    [Test]
    public void ATimedSwitchUse_GoesBackToItsDefaultStateAfterItsTime() {
        Start();
        FieldFunctionInteract lamp = Cube(6, InteractCubeControlType.Switch, defaultState: InteractCubeState.None, change: [1, 0], changeTime: 3000);
        test.TakeSent();
        // The cube was made a while before its use: its time counts from the use, not from the placing.
        typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Field!, session.Field!.FieldTick + 60_000);
        Use(lamp);
        long used = session.Field!.FieldTick;
        test.TakeSent();

        lamp.Update(used + 2999);
        Assert.That(lamp.InteractCube.State, Is.EqualTo(InteractCubeState.InUse));

        lamp.Update(used + 3000);
        Assert.That(lamp.InteractCube.State, Is.EqualTo(InteractCubeState.None));
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.FunctionCube), Is.EqualTo(1));
    }

    // A crop or an animal set down in the design planner cost nothing, and the client locks it: no harvest there, in
    // the own home or in the home of another. The cube keeps its state. Outside the planner the same request gives it.
    [TestCase(InteractCubeControlType.Farming, 0, PlotMode.DecorPlanner, false)]
    [TestCase(InteractCubeControlType.Breeding, 0, PlotMode.BlueprintPlanner, false)]
    [TestCase(InteractCubeControlType.Farming, 77, PlotMode.DecorPlanner, false)]
    [TestCase(InteractCubeControlType.Farming, 0, PlotMode.Normal, true)]
    [TestCase(InteractCubeControlType.Breeding, 77, PlotMode.Normal, true)]
    public void Harvest_InTheDesignPlanner_GivesNothing(InteractCubeControlType type, long owner, PlotMode mode, bool gives) {
        const int recipe = 9;
        const int reward = 30000101;
        Start();
        test.Register(TestGameSession.Metadata(reward));
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [recipe] = new(recipe, type == InteractCubeControlType.Farming ? MasteryType.Farming : MasteryType.Breeding, NoRewardExp: true, RequiredMastery: 0,
                RequiredMeso: 0, RequiredQuests: [], RequiredLevel: 0, RewardExp: 0, RewardMastery: 10, HighRateLimitCount: 5, NormalRateLimitCount: 10,
                RequiredItems: [], HabitatMapId: [], RewardItems: [new ItemComponent(reward, 1, 1, ItemTag.None)]),
        }));
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
        test.SetTable(new MasteryDifferentialFactorTable(new Dictionary<int, MasteryDifferentialFactorTable.Entry> { [0] = new(0, 10000) }));
        test.SetGatheringCounts();
        Plot plot = test.EnterHome(owner);
        plot.SetPlannerMode(mode);
        var cube = new InteractCube(new Vector3B(13, 0, 0), new FunctionCubeMetadata(50400013, recipe, ConfigurableCubeType.None,
            InteractCubeState.Available, type, [], 0, null));
        FieldFunctionInteract crop = test.AddFunctionCube(cube, plot);
        crop.Position = session.Player.Position;
        session.CubeStarted.Add(cube.Id);
        test.TakeSent();

        Use(crop);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(test.TakeSent().Any(packet => TestGameSession.Op(packet) == SendOp.FieldAddItem), Is.EqualTo(gives));
        Assert.That(session.Config.GatheringCounts, gives ? Has.Count.EqualTo(1) : Is.Empty);
        Assert.That(cube.State == InteractCubeState.Available, Is.EqualTo(!gives));
    }
}
