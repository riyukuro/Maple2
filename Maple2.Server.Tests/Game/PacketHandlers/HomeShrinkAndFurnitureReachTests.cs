using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// RequestCube 38 / 45 (shrink the area / the height) take cubes off the plot only when the size changed. At the
// minimum height (3) a cube of the top layer (z 3) is in bounds; the decrease kept the height and still took it off.
// FunctionCube 5 on furniture or a switch is taken only within reach of the character (the client sends it from the
// cube's action key, functioncubeobject.cpp:615); a use from across the map toggled it. A skill hit reaches farther,
// and getting up is not checked.
public class HomeShrinkAndFurnitureReachTests {
    private const int CubeItemId = 50200001;

    private TestGameSession test = null!;

    private (GameSession Session, Plot Plot) StartInHome() {
        test = new TestGameSession();
        test.SetTable(new UgcHousingPointRewardTable(new Dictionary<int, UgcHousingPointRewardTable.Entry>()));
        test.SetTable(new MasteryUgcHousingTable(new Dictionary<int, MasteryUgcHousingTable.Entry> { [1] = new(1, 0, 0) }));
        test.Register(TestGameSession.Metadata(CubeItemId));
        GameSession session = test.Start();
        session.Housing.InitNewHome("home", null);
        Plot plot = test.EnterHome();
        // The session's player has no field of its own here, so it is not moved to the safe position.
        session.Field!.Players.Clear();
        typeof(GameSession).GetField("<SeatRelease>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session, new SeatReleaseEcho()); // the uninitialized session skips its initializers
        test.TakeSent();
        return (session, plot);
    }

    private void SendCube(GameSession session, byte command) {
        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(command)));
    }

    // A placed cube as a place leaves it: its plot row, and held in the owner's furnishing inventory (a take-off
    // returns only a held cube to storage and keeps any other on the plot).
    private PlotCube Cube(Plot plot, Vector3B position) {
        GameSession session = test.Session;
        long uid = session.Item.Furnishing.AddCube(CubeItemId);
        var cube = new PlotCube(TestGameSession.Metadata(CubeItemId)) { Position = position, Type = PlotCube.CubeType.Construction };
        using (GameStorage.Request db = test.Storage.Context()) {
            cube = db.CreateCube(plot, cube)!;
        }
        cube.Position = position;
        Assert.That(session.Item.Furnishing.TryAddCube(uid, cube), Is.True);
        plot.Cubes[position] = cube;
        return cube;
    }

    [Test]
    public void DecreaseHeight_AtTheMinimum_KeepsTheTopLayer() {
        (GameSession session, Plot plot) = StartInHome();
        session.Player.Value.Home.SetHeight(Constant.MinHomeHeight);
        var top = new Vector3B(-1, -1, (int) Constant.MinHomeHeight);
        Cube(plot, top);

        SendCube(session, 45);

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Home.Height, Is.EqualTo(Constant.MinHomeHeight));
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { top }));
        });
    }

    [Test]
    public void DecreaseHeight_AboveTheMinimum_TakesOffOnlyTheCubesAboveTheNewHeight() {
        (GameSession session, Plot plot) = StartInHome();
        session.Player.Value.Home.SetHeight(5);
        var kept = new Vector3B(-1, -1, 4);
        Cube(plot, kept);
        Cube(plot, new Vector3B(-2, -1, 5));

        SendCube(session, 45);

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Home.Height, Is.EqualTo(4));
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { kept }));
        });
    }

    [Test]
    public void DecreaseHeight_SaveFails_KeepsTheHeightAndTheCubes() {
        (GameSession session, Plot plot) = StartInHome();
        session.Player.Value.Home.SetHeight(5);
        var top = new Vector3B(-1, -1, 5);
        Cube(plot, top);
        test.FailSave = _ => true;

        SendCube(session, 45);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Home.Height, Is.EqualTo(5));
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { top }));
        });
    }

    [Test]
    public void DecreaseHeight_InThePlanner_ShrinksThePlannerOnly() {
        (GameSession session, Plot plot) = StartInHome();
        session.Player.Value.Home.SetHeight(5);
        session.Player.Value.Home.EnterPlanner(PlotMode.DecorPlanner);
        var kept = new Vector3B(-1, -1, 4);
        Cube(plot, kept);
        Cube(plot, new Vector3B(-2, -1, 5));

        SendCube(session, 45);

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Home.PlannerHeight, Is.EqualTo(4));
            Assert.That(session.Player.Value.Home.Height, Is.EqualTo(5));
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { kept }));
        });
    }

    [Test]
    public void DecreaseArea_AtTheMinimum_KeepsTheCubes() {
        (GameSession session, Plot plot) = StartInHome();
        session.Player.Value.Home.SetArea(Constant.MinHomeArea);
        var edge = new Vector3B(1 - Constant.MinHomeArea, 0, 1);
        Cube(plot, edge);

        SendCube(session, 38);

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Home.Area, Is.EqualTo(Constant.MinHomeArea));
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { edge }));
        });
    }

    // HousingDownsize off: the client offers no shrink button (uihomeresizedialog.cpp:134/159), so nothing shrinks.
    [TestCase((byte) 38)]
    [TestCase((byte) 45)]
    public void Decrease_WithHousingDownsizeOff_KeepsTheSize(byte command) {
        (GameSession session, Plot plot) = StartInHome();
        session.Player.Value.Home.SetHeight(5);
        session.Player.Value.Home.SetArea(Constant.MinHomeArea + 2);
        var top = new Vector3B(-1, -1, 5);
        Cube(plot, top);
        test.SetFeaturesOff(RequestCubeHandler.DownsizeFeature);

        SendCube(session, command);

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Home.Height, Is.EqualTo(5));
            Assert.That(session.Player.Value.Home.Area, Is.EqualTo(Constant.MinHomeArea + 2));
            Assert.That(plot.Cubes.Keys, Is.EqualTo(new[] { top }));
        });
    }

    // UGCMapDelegator off: no build helper is added and nothing is answered; on, the request is answered (here with
    // the error of a name no account has).
    [TestCase(true, ExpectedResult = 1)]
    [TestCase(false, ExpectedResult = 0)]
    public int AddBuildPermission_NeedsUgcMapDelegator(bool on) {
        (GameSession session, _) = StartInHome();
        if (!on) {
            test.SetFeaturesOff(RequestCubeHandler.DelegatorFeature);
        }

        new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(57);
            writer.WriteUnicodeString("NoSuchName");
        }));

        Assert.That(session.Player.Value.Home.Builders, Is.Empty);
        return test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.ResponseCube);
    }

    private void Use(GameSession session, FieldFunctionInteract cube, byte via = 1) {
        new FunctionCubeHandler {
            FunctionCubeMetadataStorage = session.FunctionCubeMetadata,
            ServerTableMetadataStorage = test.ServerTableMetadata,
        }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteInt(1);
            writer.WriteUnicodeString(cube.InteractCube.Id);
            writer.WriteByte(via);
        }));
    }

    [TestCase(InteractCubeControlType.None, 0f, true, TestName = "Furniture_InReach_TakenIntoUse")]
    [TestCase(InteractCubeControlType.None, InteractRules.OtherReach + InteractRules.ReachSlack + 500f, false, TestName = "Furniture_AcrossTheMap_NotTaken")]
    [TestCase(InteractCubeControlType.Switch, InteractRules.OtherReach + InteractRules.ReachSlack + 500f, false, TestName = "Switch_AcrossTheMap_NotTaken")]
    public void Use_TakenOnlyInReach(InteractCubeControlType control, float distance, bool taken) {
        (GameSession session, _) = StartInHome();
        (InteractCube interact, FieldFunctionInteract cube) = AddCube(session, control, distance);

        Use(session, cube);

        Assert.That(interact.State, Is.EqualTo(taken ? InteractCubeState.InUse : interact.Metadata.DefaultState));
    }

    private (InteractCube, FieldFunctionInteract) AddCube(GameSession session, InteractCubeControlType control, float distance) {
        // A switch starts at state 0 and a use takes it to 1 (FunctionCubeUseRule.TakenState); other furniture starts available.
        InteractCubeState start = control == InteractCubeControlType.Switch ? InteractCubeState.None : InteractCubeState.Available;
        var interact = new InteractCube(new Vector3B(0, 0, 0), new FunctionCubeMetadata(CubeItemId, 0, ConfigurableCubeType.None,
            start, control, [], 0, null));
        FieldFunctionInteract cube = test.AddFunctionCube(interact);
        cube.Position = session.Player.Position + new Vector3(distance, 0, 0);
        return (interact, cube);
    }

    // A skill hit (flag 2) reaches as far as a skill's area: within SkillHitReach, not beyond.
    [TestCase(InteractRules.OtherReach + InteractRules.ReachSlack + 500f, true, TestName = "Switch_SkillHitBeyondTheActionKeyReach_Taken")]
    [TestCase(InteractRules.SkillHitReach + InteractRules.ReachSlack + 500f, false, TestName = "Switch_SkillHitAcrossTheMap_NotTaken")]
    public void SkillHit_TakenWithinTheSkillReach(float distance, bool taken) {
        (GameSession session, _) = StartInHome();
        Skills(session, cast: true);
        (InteractCube interact, FieldFunctionInteract cube) = AddCube(session, InteractCubeControlType.Switch, distance);

        Use(session, cube, via: 2);

        Assert.That(interact.State, Is.EqualTo(taken ? InteractCubeState.InUse : interact.Metadata.DefaultState));
    }

    // The skills the player has out: a cast just made, a region in the field, or none. The fixture's player and field
    // are not constructed.
    private static void Skills(GameSession session, bool cast = false, bool region = false) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.NonPublic;
        FieldManager field = session.Field!;
        typeof(Actor<Player>).GetField("<ActiveSkills>k__BackingField", any)!.SetValue(session.Player, new SkillQueue());
        var regions = new ConcurrentDictionary<int, FieldSkill>();
        typeof(FieldManager).GetField("fieldSkills", any)!.SetValue(field, regions);
        typeof(FieldManager).GetField("removedSkills", any)!.SetValue(field, new ConcurrentDictionary<int, (FieldSkill, long)>());
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Motions = [] };
        var metadata = new SkillMetadata(10000001, 1, null, property, null!, level);
        if (cast) {
            var record = new SkillRecord(metadata, 77, session.Player);
            record.Hits.Open(field.FieldTick);
            session.Player.ActiveSkills.Add(record, field.FieldTick);
        }
        if (region) {
            regions[900] = new FieldSkill(field, 900, session.Player, metadata, 1000, Vector3.Zero);
        }
    }

    // Past the action key's reach a skill hit needs a skill: a cast of the last seconds or a region of the player.
    // Before, the packet's byte alone was enough. Within the action key's reach nothing is asked.
    [TestCase(2150f, false, false, false)]
    [TestCase(2150f, true, false, true)]
    [TestCase(2150f, false, true, true)]
    [TestCase(1000f, false, false, true)]
    public void SkillHit_PastTheActionKeysReach_NeedsASkill(float distance, bool cast, bool region, bool taken) {
        (GameSession session, _) = StartInHome();
        Skills(session, cast, region);
        (InteractCube interact, FieldFunctionInteract cube) = AddCube(session, InteractCubeControlType.Switch, distance);

        Use(session, cube, via: 2);

        Assert.That(interact.State, Is.EqualTo(taken ? InteractCubeState.InUse : interact.Metadata.DefaultState));
    }

    [Test]
    public void SkillHit_WithNoSkill_LogOnly_IsTaken() {
        ProgressCheckMode mode = ProgressCheckSetting.Mode;
        ProgressCheckSetting.Mode = ProgressCheckMode.LogOnly;
        try {
            (GameSession session, _) = StartInHome();
            Skills(session);
            (InteractCube interact, FieldFunctionInteract cube) = AddCube(session, InteractCubeControlType.Switch, 2150f);

            Use(session, cube, via: 2);

            Assert.That(interact.State, Is.EqualTo(InteractCubeState.InUse));
        } finally {
            ProgressCheckSetting.Mode = mode;
        }
    }

    // A seated player moved away (a home shrink's safe move) still gets up: the seat is free for the others.
    [Test]
    public void Furniture_InUse_ReleasedFromAfar() {
        (GameSession session, _) = StartInHome();
        (InteractCube interact, FieldFunctionInteract cube) = AddCube(session, InteractCubeControlType.None, 0f);
        Use(session, cube);
        Assert.That(interact.State, Is.EqualTo(InteractCubeState.InUse));
        cube.Position = session.Player.Position + new Vector3(InteractRules.OtherReach + InteractRules.ReachSlack + 500f, 0, 0);

        Use(session, cube);

        Assert.Multiple(() => {
            Assert.That(interact.State, Is.EqualTo(InteractCubeState.Available));
            Assert.That(interact.InteractingCharacterId, Is.EqualTo(0));
        });
    }
}
