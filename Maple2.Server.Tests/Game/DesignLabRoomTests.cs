using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using Maple2.Lab;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Lab;

namespace Maple2.Server.Tests.Game;

// The design lab script host (API v1 of the design's script reference) on a lab room: each call with good and bad
// arguments, the caps and bounds, the events, Play's reset, the owner-only request and the Slime Hall example.
public partial class DesignLabRoomTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Dead_A"];
    private const int Slime = 21000029, Boss = 22000321, Friendly = 11000001, Hidden = 21000002;
    private const int FieldBoss = 23000001, DungeonBoss = 23000002, Gimmick = 21001032, SubTagged = 21000003;
    private const int Cube = 50100032, OtherCube = 50100042, CubePortal = 50100003, Plain = 20000001;

    private static ItemMetadata Furnishing(int id, bool portal = false) => TestGameSession.Metadata(id) with {
        Housing = new ItemMetadataHousing(0, 0, 0, HousingCategory.None, false, MaidId: 0),
        Install = new ItemMetadataInstall(true, 0, 0, portal, MapAttribute.none),
    };

    // The cube items the scripts use: two housing cubes, a portal cube (home only) and an item that is no cube.
    private static readonly Dictionary<int, ItemMetadata> CubeItems = new[] {
        Furnishing(Cube), Furnishing(OtherCube), Furnishing(CubePortal, portal: true), TestGameSession.Metadata(Plain),
    }.ToDictionary(item => item.Id);

    private DesignLabRoom room = null!;
    // The room's cube layer (the field's, set by Lab) and the packets it sent.
    private DesignLabCubes cubes = null!;
    private readonly List<byte[]> cubePackets = [];
    private long now;

    [TearDown]
    public void CloseRoom() {
        room?.Close();
        wall = Noon;
    }

    // A lab room the test player owns with the room set on the field; spawnable: the caster, Slime and Boss.
    private DesignLabRoom Lab(bool gameMaker = true, Func<string, bool>? banned = null, LabBudget? budget = null, TimeProvider? scriptClock = null) {
        StartCaster(Rig);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.NpcTable(Rig,
            Pooled(CasterId), Pooled(Slime), WithBasic(Pooled(Boss), basic => basic with { Class = 3 }),
            WithBasic(Pooled(Friendly), basic => basic with { Friendly = 1 }),
            WithBasic(Pooled(Hidden), basic => basic with { NotInPlayedClient = true }),
            WithBasic(Pooled(FieldBoss), basic => basic with { Class = 4 }),
            WithBasic(Pooled(DungeonBoss), basic => basic with { Class = 6 }),
            WithBasic(AiStateTests.Npc(Gimmick), basic => basic with { MainTags = ["None"] }),
            WithBasic(AiStateTests.Npc(SubTagged), basic => basic with { SubTags = ["slime"] })));
        if (gameMaker) {
            typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
                new InstanceFieldMetadata(DesignLabRules.MapId, InstanceType.GameMaker, 0, false, 0, false, 0, 0, 0, 0));
        }
        Field.SetDesignLabOwner(test.Session.CharacterId);
        // The field's own cube layer with the test's items; its packets are kept here, not sent.
        cubePackets.Clear();
        cubes = new DesignLabCubes(id => CubeItems.GetValueOrDefault(id), packet => cubePackets.Add(packet.ToArray()));
        typeof(FieldManager).GetField("<DesignLabCubes>k__BackingField", Any)!.SetValue(Field, cubes);
        now = Field.FieldTick;
        room = new DesignLabRoom(Field, test.Session.CharacterId, banned ?? (text => text.Contains("darn")), () => now, null,
            budget, new LabCooldowns(LabBudget.Default), scriptClock) { RunClock = new FakeTicks() };
        typeof(FieldManager).GetField("<DesignLab>k__BackingField", Any)!.SetValue(Field, room);
        test.Session.Player.Position = new Vector3(0, 0, 150);
        test.TakeSent();
        return room;
    }

    // An npc a region spawn can pick: it has a main spawn tag.
    private static NpcMetadata Pooled(int id) => WithBasic(AiStateTests.Npc(id), basic => basic with { MainTags = ["slime"] });

    private static NpcMetadata WithBasic(NpcMetadata npc, Func<NpcMetadataBasic, NpcMetadataBasic> change) => npc with { Basic = change(npc.Basic) };

    private void Play(string lua) {
        LabResult result = room.Play(lua);
        Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), result.Message);
    }

    // Asserts a line holds; a failed assert fails the test with the script's message.
    private void True(string line) {
        LabResult result = room.Execute($"assert({line})");
        Assert.That(result.Status, Is.EqualTo(LabStatus.Ok), $"{line}: {result.Message}");
    }

    private string Error(string line) {
        LabResult result = room.Execute(line);
        Assert.That(result.Status, Is.EqualTo(LabStatus.Error), $"{line} ran");
        return result.Message!;
    }

    private void Tick(long ms) {
        now += ms;
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, now);
        room.Update();
    }

    private int SentOf(SendOp op) => test.TakeSent().Count(packet => TestGameSession.Op(packet) == op);

    // The text of the owner's chat lines (notices) sent since the last take.
    // The owner's chat lines (plain notices) sent since the last take, one per line: op, command, flags, a localized
    // flag, an int, then the text as a u16 length + UTF-16.
    private string Notices() => string.Join("\n", test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.Notice && packet[5] == 0)
        .Select(packet => Encoding.Unicode.GetString(packet, 12, BitConverter.ToUInt16(packet, 10) * 2)));

    private void Kill(FieldNpc target) {
        var property = (SkillMetadataProperty) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        SkillMetadataAttack attack = Attack("p0") with {
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 1_000_000,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        target.ApplyDamage(test.Session.Player, new DamageRecord(skill, attack), attack);
        target.Update(now + 1);
    }

    // The script's npcs in spawn order.
    private List<FieldNpc> ScriptNpcs() => Field.Mobs.Values.Where(mob => mob != npc).OrderBy(mob => mob.ObjectId).ToList();

    #region build
    [Test]
    public void Cube_PlacesInFreeCells() {
        Lab();
        Play("c = cube(50100032, -9, -9, 1, 90)");
        True("type(c) == 'number' and cube_at(-9, -9, 1) == c");
        True("cube_at(-8, -9, 1) == nil");
        Assert.That(cubes.Count, Is.EqualTo(1));
        Assert.That(Error("cube(50100032, -9, -9, 1)"), Does.Contain("cube: That cell already holds a cube."));
        Assert.That(Error("cube(50100032, 0, 0, 0)"), Does.Contain("cube: The start floor stays."), "the map's floor");
        Assert.That(Error("cube(50100032, 25, 0, 1)"), Does.Contain("outside the room"));
        Assert.That(Error("cube(50100032, 0, 0, 24)"), Does.Contain("outside the room"));
        Assert.That(Error("cube(50100032, -8, -8, 1, 45)"), Does.Contain("cube: Rotation is 0, 90, 180 or 270."));
        Assert.That(Error("cube(0, -8, -8, 1)"), Does.Contain("cube: That item is not a cube for the lab."));
        Assert.That(Error($"cube({CubePortal}, -8, -8, 1)"), Does.Contain("not a cube for the lab"), "a portal cube is for homes");
        Assert.That(Error($"cube({Plain}, -8, -8, 1)"), Does.Contain("not a cube for the lab"));
        Assert.That(Error("cube('a', -8, -8, 1)"), Does.Contain("whole number"));
        Assert.That(Error("cube(50100032, 2.5, 2, 1)"), Does.Contain("whole number"));
        Assert.That(cubes.Count, Is.EqualTo(1));
    }

    [Test]
    public void Fill_SkipsTakenCellsAndTheMapFloor() {
        Lab();
        Play("cube(50100042, -5, 0, 0) n = fill(50100042, -5, -1, 0, -3, 0, 0)");
        // 3 x 2 cells: (-5, 0) was taken, (-4..-3, -1..0) are the map's floor: only (-5, -1) is new.
        True("n == 1");
        Assert.That(cubes.Count, Is.EqualTo(2));
        True("fill(50100042, -9, -9, 1, -8, -8, 2) == 8");
        Assert.That(Error("fill(50100042, -9, -9, 1, 30, 2, 2)"), Does.Contain("outside the room"));
        Assert.That(Error("fill(50100042, -9, -9, 1, 2, 2)"), Does.Contain("whole number"));
        Assert.That(Error("fill(50100042, -7, -7, 3, -6, -6, 4, 10)"), Does.Contain("fill: Rotation is 0, 90, 180 or 270."));
        // A bad rotation is refused before the call draws its units: two refused 4000-cell fills (8000 units each, if
        // charged) fit one run.
        LabResult refused = room.Execute("for i = 1, 2 do local ok, e = pcall(fill, 50100042, -24, -24, 1, -15, -5, 20, 45) "
            + "assert(not ok and e:find('fill: Rotation is', 1, true), e) end");
        Assert.That(refused.Status, Is.EqualTo(LabStatus.Ok), refused.Message);
        Assert.That(Error($"fill({Plain}, -7, -7, 3, -6, -6, 4)"), Does.Contain("fill: That item is not a cube for the lab."));
        Assert.That(cubes.Count, Is.EqualTo(10));
    }

    [Test]
    public void Uncube_RemovesAndDeadHandlesAreNil() {
        Lab();
        Play("a = cube(50100032, -9, -9, 1) b = cube(50100032, -8, -9, 1) cube(50100032, -7, -9, 1)");
        True("uncube(a) == true and uncube(a) == nil and cube_at(-9, -9, 1) == nil");
        True("uncube_at(-8, -9, 1) == true and uncube_at(-8, -9, 1) == nil");
        True("uncube(nil) == nil");
        Assert.That(Error("uncube('x')"), Does.Contain("handle"));
        Assert.That(Error("uncube_at(-9, -9, 99)"), Does.Contain("outside the room"));
        True("uncube_at(0, 0, 0) == nil and uncube_at(-5, -5, 5) == nil");
        True("uncube_all() == 1 and uncube_all() == 0");
        Assert.That(cubes.Count, Is.EqualTo(0));
        Assert.That(Error("cube_at(1, 1)"), Does.Contain("whole number"));
    }

    [Test]
    public void Cubes_CapAt4000() {
        Lab();
        // 20 x 20 x 10 cells.
        Play("n = fill(50100032, -24, -24, 1, -5, -5, 10)");
        True("n == 4000");
        Assert.That(Error("cube(50100032, -1, -1, 5)"), Does.Contain("at most 4000"));
        True("uncube_at(-24, -24, 1)");
        True("type(cube(50100032, -1, -1, 5)) == 'number'");
        // A fill that would pass the cap places nothing.
        True("uncube_at(-1, -1, 5) and uncube_at(-23, -24, 1)");
        Assert.That(Error("fill(50100032, -2, -2, 1, -2, -2, 3)"), Does.Contain("fill: A room holds at most 4000 cubes."));
        Assert.That(cubes.Count, Is.EqualTo(3998));
    }

    // The script's cubes are the field's own layer's, placed as the script's, and every change goes to the room naming
    // the room's actor: one place, one LoadCubes for a fill, one remove each, and Play's reset removes them the same way.
    [Test]
    public void ScriptCubes_GoToTheFieldsLayerAsTheRoomsActor() {
        Lab();
        // The test field has no actor of its own: one as a field gets at its start.
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(Field, new FieldActor(Field, 99, Field.Metadata, null!));
        int actor = Field.DesignLabActorId;
        Assert.That(actor, Is.EqualTo(99));
        Assert.That(room.Cubes, Is.SameAs(Field.DesignLabCubes));

        Play("c = cube(50100032, -9, -9, 1, -90)");
        PlotCube cube = cubes.Snapshot().Single();
        Assert.That((cube.ItemId, cube.Position, cube.Rotation), Is.EqualTo((Cube, new Vector3B(-9, -9, 1), 270f)));
        True($"c == {cube.Id} and cube_at(-9, -9, 1) == c");
        Assert.That(cubePackets.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CubePacket.PlaceCube(actor, cube).ToArray()) }));

        cubePackets.Clear();
        True("fill(50100042, -8, -9, 1, -7, -9, 1, 360) == 2");
        List<PlotCube> filled = cubes.Snapshot().Where(other => other.ItemId == OtherCube).OrderBy(other => other.Position.X).ToList();
        Assert.That(filled.Select(other => (other.Position, other.Rotation)), Is.EqualTo(new[] { (new Vector3B(-8, -9, 1), 0f), (new Vector3B(-7, -9, 1), 0f) }));
        Assert.That(cubePackets.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(LoadCubesPacket.Load(filled).ToArray()) }));

        cubePackets.Clear();
        True("uncube(c) == true and uncube_at(-8, -9, 1) == true");
        Play("");
        Assert.That(cubePackets.Select(Convert.ToHexString), Is.EqualTo(new[] {
            Convert.ToHexString(CubePacket.RemoveCube(actor, new Vector3B(-9, -9, 1)).ToArray()),
            Convert.ToHexString(CubePacket.RemoveCube(actor, new Vector3B(-8, -9, 1)).ToArray()),
            Convert.ToHexString(CubePacket.RemoveCube(actor, new Vector3B(-7, -9, 1)).ToArray()),
        }));
        Assert.That(cubes.Count, Is.Zero);

        // uncube_all too: Play's reset above and this clear are two callers of the layer's Clear.
        Play("cube(50100032, -6, -9, 1)");
        cubePackets.Clear();
        True("uncube_all() == 1");
        Assert.That(cubePackets.Select(Convert.ToHexString), Is.EqualTo(new[] {
            Convert.ToHexString(CubePacket.RemoveCube(actor, new Vector3B(-6, -9, 1)).ToArray()),
        }));
    }

    // uncube_all draws its units by the script's cubes, not the owner's hand-built ones it leaves.
    [Test]
    public void UncubeAll_PaysForTheScriptsCubesOnly() {
        Lab();
        Assert.That(cubes.Fill(Cube, -24, -24, 1, -15, -5, 15, 0, out int hand), Is.EqualTo(DesignLabCubes.Result.Placed));
        Assert.That(hand, Is.EqualTo(3000));
        Play("cube(50100032, -10, -10, 1)");
        // A full box refused at the cap still takes 8000 of the run's 10,000: clearing the one script cube (2) fits,
        // a charge for the owner's 3000 too (6002) would not.
        True("not pcall(fill, 50100032, -24, -24, 1, -15, -5, 20) and uncube_all() == 1");
        Assert.That(cubes.Count, Is.EqualTo(3000));
    }

    [TestCase(-24, -24, 0, true)]
    [TestCase(0, 0, 23, true)]
    [TestCase(-25, 0, 1, false)]
    // x 1 and y 1 are the map's walls.
    [TestCase(1, 0, 1, false)]
    [TestCase(0, -25, 1, false)]
    [TestCase(0, 1, 1, false)]
    [TestCase(-1, -1, -1, false)]
    [TestCase(-1, -1, 24, false)]
    public void Bounds_AreTheRoomsCells(int x, int y, int z, bool inside) {
        Lab();
        Play("");
        LabResult result = room.Execute($"cube(50100032, {x}, {y}, {z})");
        Assert.That(result.Ok, Is.EqualTo(inside), result.Message);
        Assert.That(DesignLabCells.Inside(new LabCell(x, y, z)), Is.EqualTo(inside));
    }

    [Test]
    public void Cells_AreWorldUnits() {
        Assert.That(DesignLabCells.World(new LabCell(2, -3, 1)), Is.EqualTo(new Vector3(300, -450, 150)));
        Assert.That(DesignLabCells.Of(new Vector3(310, -440, 150)), Is.EqualTo(new LabCell(2, -3, 1)));
        Assert.That(DesignLabCells.Of(new Vector3(0, 0, 140)), Is.EqualTo(new LabCell(0, 0, 0)));
        Assert.That(DesignLabCells.Of(new Vector3(0, 0, 175)), Is.EqualTo(new LabCell(0, 0, 1)), "a player stands a little above the cube");
    }
    #endregion

    #region npcs
    [Test]
    public void Spawn_MakesAMonsterOfTheList() {
        Lab();
        Play($"n = spawn({Slime}, -8, -8, 1, 270)");
        Assert.That(SentOf(SendOp.FieldAddNpc), Is.EqualTo(1));
        FieldNpc slime = ScriptNpcs().Single();
        Assert.That(slime.Value.Id, Is.EqualTo(Slime));
        Assert.That(slime.Rotation.Z, Is.EqualTo(-90).Within(0.01), "270 degrees");
        True("alive(n) == true");
        True("select('#', hp(n)) == 2");
        True($"hp(n) == {slime.Stats.Values[BasicAttribute.Health].Current} and select(2, hp(n)) == {slime.Stats.Values[BasicAttribute.Health].Total}");
        // The test's npc table has no store behind it, so an unknown id fails inside the lookup; still an error, no spawn.
        Error("spawn(99, -8, -8, 1)");
        Assert.That(Error($"spawn({Friendly}, -8, -8, 1)"), Does.Contain("not allowed"));
        Assert.That(Error($"spawn({Hidden}, -8, -8, 1)"), Does.Contain("not allowed"));
        Assert.That(Error($"spawn({Slime}, -8, -8, 30)"), Does.Contain("outside the room"));
        Assert.That(Error($"spawn({Slime}, -8, -8, 1, 'east')"), Does.Contain("number"));
        Assert.That(ScriptNpcs(), Has.Count.EqualTo(1));
    }

    // Monsters of the normal field pool: a field boss, a dungeon boss and an npc no region spawn picks are refused; an
    // elite and an npc with only a sub tag are not.
    [Test]
    public void Spawn_OnlyTheFieldPool() {
        Lab();
        Play("");
        Assert.That(Error($"spawn({FieldBoss}, -8, -8, 1)"), Does.Contain("not allowed"));
        Assert.That(Error($"spawn({DungeonBoss}, -8, -8, 1)"), Does.Contain("not allowed"));
        Assert.That(Error($"spawn({Gimmick}, -8, -8, 1)"), Does.Contain("not allowed"));
        True($"spawn({Boss}, -8, -8, 1) ~= nil");
        True($"spawn({SubTagged}, -7, -8, 1) ~= nil");
        Assert.That(ScriptNpcs(), Has.Count.EqualTo(2));
    }

    [Test]
    public void Despawn_KillsTheHandle() {
        Lab();
        Play($"n = spawn({Slime}, -8, -8, 1)");
        True("despawn(n) == true and despawn(n) == nil");
        True("alive(n) == false and hp(n) == nil and talk(n, 'hi') == nil");
        True("alive(12345) == false and alive(nil) == false");
        Assert.That(Error("despawn({})"), Does.Contain("handle"));
        Field.Scheduler.InvokeAll();
        Assert.That(ScriptNpcs(), Is.Empty);
    }

    [Test]
    public void Npcs_ListsTheLiveOnes() {
        Lab();
        Play($"a = spawn({Slime}, -8, -8, 1) b = spawn({Slime}, -7, -8, 1) c = spawn({Slime}, -6, -8, 1) despawn(b)");
        True("#npcs() == 2 and npcs()[1] == a and npcs()[2] == c");
        Kill(ScriptNpcs().First());
        True("#npcs() == 1 and npcs()[1] == c and alive(a) == false and hp(a) == nil");
    }

    [Test]
    public void Spawn_CapsAt10ASecond() {
        Lab();
        Play($"for i = 1, 10 do spawn({Slime}, i - 11, -8, 1) end");
        Assert.That(Error($"spawn({Slime}, -9, -7, 1)"), Does.Contain("10 spawns a second"));
        now += 999;
        Assert.That(Error($"spawn({Slime}, -9, -7, 1)"), Does.Contain("10 spawns a second"));
        now += 1;
        True($"spawn({Slime}, -9, -7, 1)");
    }

    [Test]
    public void Npcs_CapAt50Alive() {
        Lab();
        Play("");
        for (int second = 0; second < 5; second++) {
            True($"(function() for i = 1, 10 do spawn({Slime}, i - 11, {second - 9}, 1) end return true end)()");
            now += 1000;
        }
        Assert.That(room.NpcCount, Is.EqualTo(50));
        Assert.That(Error($"spawn({Slime}, -9, -1, 1)"), Does.Contain("at most 50 npcs"));
        Kill(ScriptNpcs().First());
        True($"spawn({Slime}, -9, -1, 1)");
        Assert.That(room.NpcCount, Is.EqualTo(50));
    }

    [Test]
    public void Talk_ShowsABalloon() {
        Lab();
        Play($"n = spawn({Slime}, -8, -8, 1)");
        test.TakeSent();
        True("talk(n, 'hello', 2) == true");
        Assert.That(SentOf(SendOp.Cinematic), Is.EqualTo(1));
        Assert.That(Error("talk(n, 'darn it')"), Does.Contain("banned word"));
        Assert.That(Error("talk(n, 5)"), Does.Contain("must be a string"));
        Assert.That(Error("talk(n, 'x', 0)"), Does.Contain("seconds"));
        Assert.That(Error($"talk(n, '{new string('a', 301)}')"), Does.Contain("longer than"));
    }
    #endregion

    #region portals and areas
    [Test]
    public void Portal_ExitAndMoveTargets() {
        Lab();
        Play("e = portal(-9, -9, 1, 'exit') m = portal(-8, -8, 1, {-4, -4, 1})");
        Assert.That(SentOf(SendOp.FieldPortal), Is.EqualTo(2));
        FieldPortal[] made = Field.GetPortals().Where(portal => portal.Value.Id >= DesignLabRoom.PortalIdBase).OrderBy(portal => portal.Value.Id).ToArray();
        Assert.That(made, Has.Length.EqualTo(2));
        Assert.That(made[0].Position, Is.EqualTo(new Vector3(-1350, -1350, 150)));
        // A spawned type with a model: the client makes no portal of a type 0 one the map does not place.
        Assert.That(made.Select(portal => (portal.Value.Type, portal.Model)),
            Is.All.EqualTo((PortalType.Event, "Eff_Com_Portal_E")));

        // The move portal takes the player to its cell.
        Assert.That(room.UsePortal(test.Session, made[1]), Is.True);
        Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(new LabCell(-4, -4, 1)));
        Assert.That(Error("portal(-9, -9, 1, 'home')"), Does.Contain("target"));
        Assert.That(Error("portal(-9, -9, 1, {-9, -9, 99})"), Does.Contain("outside the room"));
        Assert.That(Error("portal(-9, -9, 1, 'exit', -1)"), Does.Contain("seconds"));
        True("portal(-7, -7, 1, {x = -9, y = -8, z = 3})");
    }

    [Test]
    public void Portal_OpensForItsSeconds() {
        Lab();
        Play("p = portal(-9, -9, 1, 'exit', 2)");
        Tick(1999);
        Assert.That(room.PortalCount, Is.EqualTo(1));
        Tick(1);
        Assert.That(room.PortalCount, Is.EqualTo(0));
        Assert.That(Field.GetPortals().Any(portal => portal.Value.Id >= DesignLabRoom.PortalIdBase), Is.False);
        True("portal_on(p, true) == nil");
    }

    [Test]
    public void PortalOn_HidesAndShows() {
        Lab();
        Play("p = portal(-9, -9, 1, 'exit')");
        test.TakeSent();
        FieldPortal made = Field.GetPortals().Single(portal => portal.Value.Id >= DesignLabRoom.PortalIdBase);
        True("portal_on(p, false) == true");
        Assert.That(made.Enabled || made.Visible, Is.False);
        Assert.That(SentOf(SendOp.FieldPortal), Is.EqualTo(1));
        True("portal_on(p, true) == true");
        Assert.That(made.Enabled && made.Visible, Is.True);
        Assert.That(Error("portal_on(p, 1)"), Does.Contain("true or false"));
    }

    [Test]
    public void Portals_CapAt20() {
        Lab();
        Play("for i = 1, 20 do portal(i - 21, -9, 1, 'exit') end");
        Assert.That(Error("portal(-9, -8, 1, 'exit')"), Does.Contain("at most 20 portals"));
    }

    [Test]
    public void Box_FiresEnterAndLeave() {
        Lab();
        Play("""
            b = box(-7, -9, 1, -9, -7, 2)
            seen = {}
            on('enter', function(box, p) seen[#seen + 1] = 'enter' .. (box == b and p == owner() and '' or '?') end)
            on('leave', function(box, p) seen[#seen + 1] = 'leave' .. (box == b and p == owner() and '' or '?') end)
            """);
        Tick(100);
        True("#seen == 0 and players_in(b) == 0");
        test.Session.Player.Position = new Vector3(-1200, -1200, 150);
        Tick(100);
        True("#seen == 1 and seen[1] == 'enter' and players_in(b) == 1");
        Tick(100);
        True("#seen == 1");
        test.Session.Player.Position = new Vector3(-900, -1200, 150);
        Tick(100);
        True("#seen == 2 and seen[2] == 'leave' and players_in(b) == 0");
        True("players_in(9999) == nil");
        Assert.That(Error("box(-9, -9, 1, 2, 2)"), Does.Contain("whole number"));
        Assert.That(Error("box(-9, -9, 1, -8, -8, 40)"), Does.Contain("outside the room"));
    }

    [Test]
    public void Boxes_CapAt30() {
        Lab();
        Play("for x = -14, 0 do for y = -9, -8 do box(x, y, 1, x, y, 1) end end");
        Assert.That(Error("box(-9, -9, 1, -9, -9, 1)"), Does.Contain("at most 30 boxes"));
    }
    #endregion

    #region players
    [Test]
    public void Players_OwnerAndMove() {
        Lab();
        TestGameSession other = SecondPlayer();
        Play("");
        True("#players() == 2 and type(owner()) == 'number'");
        True("players()[1] == owner() or players()[2] == owner()");
        True("move(owner(), -3, -2, 1) == true");
        Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(new LabCell(-3, -2, 1)));
        True("move(99999, -9, -9, 1) == nil and move(nil, -9, -9, 1) == nil");
        Assert.That(Error("move(owner(), -9, -9, 50)"), Does.Contain("outside the room"));
        Assert.That(DesignLabCells.Of(other.Session.Player.Position), Is.Not.EqualTo(new LabCell(-3, -2, 1)));
    }

    // A target cell with no floor directly below it: move() says false and the player stays where it was. One cell past
    // the map's floor and two cells above it are refused (the navmesh search would reach both).
    [Test]
    public void Move_OffTheFloor_ReturnsFalseAndStays() {
        Lab();
        Play("");
        True("move(owner(), -3, -2, 1) == true");
        foreach (string target in new[] { "-20, -12, 1", "-5, 0, 1", "-4, -5, 1", "-5, -4, 1", "0, 0, 3", "-3, -2, 2", "-3, -2, 0" }) {
            True($"move(owner(), {target}) == false");
            Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(new LabCell(-3, -2, 1)), target);
        }
        True("move(owner(), -4, -4, 1) == true");
        Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(new LabCell(-4, -4, 1)));
    }

    // A cube built while the script runs (the console, a timer) is a floor at once; one removed is not.
    [Test]
    public void Move_OntoACubeBuiltMidRun_ReturnsTrue() {
        Lab();
        Play("");
        True("move(owner(), -8, -8, 1) == false");
        Assert.That(room.Execute("cube(50100032, -8, -8, 0)").Status, Is.EqualTo(LabStatus.Ok));
        True("move(owner(), -8, -8, 1) == true");
        Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(new LabCell(-8, -8, 1)));
        True("move(owner(), -8, -7, 1) == false");
        Assert.That(room.Execute("uncube_at(-8, -8, 0)").Status, Is.EqualTo(LabStatus.Ok));
        True("move(owner(), -8, -8, 1) == false");
    }

    // A target cell a cube occupies is refused too (the player would stand inside it), also above a floor cube.
    [Test]
    public void Move_IntoABuiltCube_ReturnsFalseAndStays() {
        Lab();
        Play("");
        True("move(owner(), -3, -2, 1) == true");
        Assert.That(room.Execute("cube(50100032, -3, -3, 1) cube(50100032, -8, -8, 0) cube(50100032, -8, -8, 1)").Status, Is.EqualTo(LabStatus.Ok));
        True("move(owner(), -3, -3, 1) == false");
        True("move(owner(), -8, -8, 1) == false");
        Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(new LabCell(-3, -2, 1)));
        Assert.That(room.Execute("uncube_at(-3, -3, 1)").Status, Is.EqualTo(LabStatus.Ok));
        True("move(owner(), -3, -3, 1) == true");
    }

    // A same-room portal onto a cell with no floor keeps the player in place and tells it why.
    [Test]
    public void Portal_OffTheFloorTarget_StaysAndSaysWhy() {
        Lab();
        Play("p = portal(-8, -8, 1, {-5, 0, 1})");
        FieldPortal made = Field.GetPortals().Single(portal => portal.Value.Id >= DesignLabRoom.PortalIdBase);
        LabCell before = DesignLabCells.Of(test.Session.Player.Position);
        test.TakeSent();
        Assert.That(room.UsePortal(test.Session, made), Is.True);
        Assert.That(DesignLabCells.Of(test.Session.Player.Position), Is.EqualTo(before));
        Assert.That(Notices(), Does.Contain("no floor"));
    }
    #endregion

    #region text
    [Test]
    public void Say_OneLineASecondFiltered() {
        Lab();
        Play("");
        True("say('hello') == true");
        Assert.That(Notices(), Does.Contain("hello"));
        True("say('again') == false");
        Assert.That(Notices(), Does.Contain("one line a second"));
        now += 1000;
        True("say('later') == true");
        Assert.That(Error("say('darn')"), Does.Contain("banned word"));
        Assert.That(Error("say(nil)"), Does.Contain("must be a string"));
    }

    [Test]
    public void Banner_OneLineASecondFiltered() {
        Lab();
        Play("");
        test.TakeSent();
        True("banner('Go!', 3) == true");
        Assert.That(SentOf(SendOp.MassiveEvent), Is.EqualTo(1));
        True("banner('Again') == false");
        now += 1000;
        True("banner('Later') == true");
        Assert.That(Error("banner('darn')"), Does.Contain("banned word"));
        Assert.That(Error("banner('x', 31)"), Does.Contain("seconds"));
    }

    [Test]
    public void Banner_GoesOutAsTyped() {
        Lab();
        Play("");
        test.TakeSent();
        True("banner(\"Bo's A & B\") == true");
        // A banner: op, command, type, then the text as a u16 length + UTF-16.
        byte[] packet = test.TakeSent().Single(sent => TestGameSession.Op(sent) == SendOp.MassiveEvent);
        Assert.That(Encoding.Unicode.GetString(packet, 6, BitConverter.ToUInt16(packet, 4) * 2), Is.EqualTo("Bo's A & B"));
        now += 1000;
        Assert.That(Error("banner('<b>big</b>')"), Does.Contain("may not hold < or >"));
        Assert.That(Error("finish('clear', 'a > b')"), Does.Contain("may not hold < or >"));
    }

    [Test]
    public void Caption_ShowsTitleAndText() {
        Lab();
        Play("");
        test.TakeSent();
        True("caption('Hall', 'Clear it', 2) == true");
        // The key mode goes on, then the caption.
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:1", "10" }));
        Assert.That(Error("caption('Hall')"), Does.Contain("must be a string"));
        Assert.That(Error("caption('darn', 'x')"), Does.Contain("banned word"));
    }

    [Test]
    public void Caption_RunsInTheCinematicKeyModeForItsTime() {
        Lab();
        Play("");
        test.TakeSent();
        True("caption('Hall', 'Clear it', 3) == true");
        test.TakeSent();
        Tick(1500);
        // A second caption while one shows keeps the key mode on (sent again, for a player who came in since); a shorter
        // one does not cut the first's time.
        True("caption('Next', 'On', 1) == true");
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:1", "10" }));
        Tick(1000);
        Assert.That(Cinematics(), Is.Empty);
        Tick(1000);
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:0" }));
        Tick(5000);
        Assert.That(Cinematics(), Is.Empty);
    }

    [Test]
    public void Caption_KeyModeEndsWhenTheRoomResets() {
        Lab();
        Play("caption('Hall', 'Clear it', 10)");
        test.TakeSent();
        Play("");
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:0" }));
    }

    // Chained captions hold the key mode at most 30 s from its first: a caption that would run past it is cut to it,
    // and after the mode ends no caption starts it again for 10 s.
    [Test]
    public void Caption_ChainedCallsCannotExceed30Seconds() {
        Lab();
        Play("");
        test.TakeSent();
        True("caption('A', 'B', 30) == true");
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:1", "10" }));
        Tick(20_000);
        True("caption('A', 'B', 30) == true");
        Assert.That(CaptionMs(), Is.EqualTo(10_000), "cut to the mode's 30 s");
        Tick(9_000);
        True("caption('A', 'B', 30) == true");
        Assert.That(CaptionMs(), Is.EqualTo(1_000));
        Tick(999);
        Assert.That(Cinematics(), Is.Empty);
        Tick(1);
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:0" }));
        Tick(1_000);
        True("caption('A', 'B', 30) == false");
        Assert.That(Cinematics(), Is.Empty, "the cooldown");
        Tick(9_000);
        True("caption('A', 'B', 5) == true");
        Assert.That(Cinematics(), Is.EqualTo(new[] { "1:1", "10" }));
    }

    // finish() ends the key mode: the finish banner and the results are not shown in it.
    [Test]
    public void Caption_EndedByFinish() {
        Lab();
        Play("caption('Win', 'Soon', 15)");
        test.TakeSent();
        True("finish('clear', 'Cleared!') == nil");
        List<byte[]> sent = test.TakeSent();
        int off = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.Cinematic && packet[2] == 1 && packet[3] == 0);
        int banner = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.MassiveEvent);
        Assert.That(off, Is.GreaterThanOrEqualTo(0), "the key mode goes off");
        Assert.That(off, Is.LessThan(banner), "before the finish banner");
    }

    // The field stops ticking when its last player leaves: the key mode ends then (with no cooldown: no one is held
    // in it), so a caption after the owner comes back starts a new mode with its own 30 s.
    [Test]
    public void Caption_ClearedWhenRoomEmpties() {
        Lab();
        Play("caption('Hall', 'Clear it', 30)");
        FieldPlayer player = test.Session.Player;
        // FieldManager.RemovePlayer takes the player out, then tells the room (the test session has no ride to leave).
        Assert.That(Field.Players.TryRemove(player.ObjectId, out _), Is.True);
        room.PlayerLeft();
        now += 25_000; // the empty field does not tick
        Field.Players[player.ObjectId] = player;
        test.TakeSent();
        True("caption('Hall', 'Clear it', 10) == true");
        Assert.That(CaptionMs(), Is.EqualTo(10_000));
    }

    // The shown time (ms) of the one caption sent since the last take.
    private int CaptionMs() {
        byte[] caption = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.Cinematic && packet[2] == 10);
        return BitConverter.ToInt32(caption, caption.Length - 16);
    }

    // The cinematic packets sent since the last take: the command, and for the key mode its flag.
    private string[] Cinematics() => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.Cinematic)
        .Select(packet => packet[2] == 1 ? $"1:{packet[3]}" : packet[2].ToString())
        .ToArray();

    [Test]
    public void Log_GoesToTheOwner() {
        Lab();
        Play("log('ready', 3)");
        Assert.That(Notices(), Does.Contain("ready"));
    }

    [Test]
    public void Log_SpacesOutItsValues() {
        Lab();
        Play("log(42, true, nil)");
        string lines = Notices();
        Assert.That(lines, Does.Contain("42    true    nil"));
        Assert.That(lines, Does.Not.Contain("\t"));
    }

    [Test]
    public void Errors_ComeBackAsChatLines() {
        Lab();
        Play("");
        test.TakeSent();
        room.Execute("cube(1, 99, 0, 0)");
        Assert.That(Notices(), Does.Contain("[lab] line 1: cube: cell (99, 0, 0) is outside the room"));
        // A console line after the room closed starts a new state (a REPL with no state makes one).
        room.Close();
        Assert.That(room.Run("x = 1").Status, Is.EqualTo(LabStatus.Ok));
    }
    #endregion

    #region time and events
    [Test]
    public void Timer_FiresAndShows() {
        Lab();
        Play("fired = {} on('timer', function(name) fired[#fired + 1] = name end) timer('t', 1.5, true) timer('quiet', 1)");
        Assert.That(SentOf(SendOp.Trigger), Is.EqualTo(1), "only the shown one");
        Assert.That(Field.Timers.ContainsKey("lab.t"), Is.True);
        Tick(1000);
        True("#fired == 1 and fired[1] == 'quiet'");
        Tick(500);
        True("#fired == 2 and fired[2] == 't'");
        Assert.That(Field.Timers.ContainsKey("lab.t"), Is.False);
        Assert.That(Error("timer('', 1)"), Does.Contain("name"));
        Assert.That(Error("timer('x', 0)"), Does.Contain("seconds"));
        Assert.That(Error("timer('x', 1, 'yes')"), Does.Contain("true or false"));
    }

    [Test]
    public void AfterEveryAndCancel() {
        Lab();
        Play("a, e = 0, 0 after(0.5, function() a = a + 1 end) id = every(1, function() e = e + 1 end) gone = after(0.5, function() a = 100 end) cancel(gone)");
        Tick(500);
        True("a == 1 and e == 0");
        Tick(500);
        True("a == 1 and e == 1");
        Tick(1000);
        True("e == 2");
        True("cancel(id) == true and cancel(id) == nil");
        Tick(3000);
        True("e == 2 and a == 1");
        Assert.That(Error("after(0.05, function() end)"), Does.Contain("from 0.1"));
        Assert.That(Error("after(1, 5)"), Does.Contain("a function is needed"));
        Assert.That(Error("every('x', function() end)"), Does.Contain("number"));
    }

    [Test]
    public void Timers_CapAt20Shared() {
        Lab();
        Play("for i = 1, 10 do timer('t' .. i, 60) end for i = 1, 10 do after(60, function() end) end");
        Assert.That(room.TimerCount, Is.EqualTo(20));
        Assert.That(Error("timer('x', 60)"), Does.Contain("at most 20 timers"));
        Assert.That(Error("every(60, function() end)"), Does.Contain("at most 20 timers"));
        // A named timer started again replaces itself.
        True("timer('t1', 30)");
    }

    [Test]
    public void Now_CountsFromPlay() {
        Lab();
        now += 5000;
        Play("");
        now += 2500;
        True("now() == 2.5");
    }

    [Test]
    public void On_KnowsTheEvents() {
        Lab();
        Play("");
        Assert.That(Error("on('click', function() end)"), Does.Contain("unknown event click"));
        Assert.That(Error("on('timer', 5)"), Does.Contain("a function is needed"));
        True("on('timer', nil) == nil");
    }

    [Test]
    public void PlayerDead_FiresWithTheHandle() {
        Lab();
        test.Session.Ride = new RideManager(test.Session);
        Play("dead = nil on('player_dead', function(p) dead = p end)");
        // The room hears of the death first; the rest of a player's death needs managers the test session leaves out.
        try {
            typeof(FieldPlayer).GetMethod("OnDeath", Any)!.Invoke(test.Session.Player, null);
        } catch (TargetInvocationException e) when (e.InnerException is NullReferenceException) { }
        Tick(100);
        True("dead == owner()");
    }

    [Test]
    public void Finish_ShowsTheResultAndStopsHandlers() {
        Lab();
        Play("hits = 0 on('timer', function() hits = hits + 1 end) timer('a', 1, true) timer('b', 2) after(1, function() hits = 50 end)");
        test.TakeSent();
        True("finish('clear', 'Done!') == nil");
        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon), Is.EqualTo(1));
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.MassiveEvent), Is.EqualTo(1));
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.Trigger), Is.EqualTo(1), "the shown timer ends");
        Tick(3000);
        True("hits == 0");
        Assert.That(room.Finished, Is.True);
        Assert.That(Error("finish('fail')"), Does.Contain("already finished"));
        Play("");
        Assert.That(Error("finish('win')"), Does.Contain("\"clear\" or \"fail\""));
        Assert.That(Error("finish('fail', 'darn')"), Does.Contain("banned word"));
    }

    // finish() sends the reward window its title and the run's time since Play (whole seconds), clear or fail.
    [TestCase("clear", true)]
    [TestCase("fail", false)]
    public void Finish_SendsTheRunTime(string result, bool win) {
        Lab();
        Play("x = 1");
        now += 65_900;
        True($"finish('{result}') == nil");

        byte[] reward = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.DungeonReward);

        Assert.Multiple(() => {
            Assert.That(reward[2], Is.EqualTo(0), "the dungeon result mode");
            Assert.That(reward[3], Is.EqualTo(win ? 1 : 0), "the win flag");
            Assert.That(BitConverter.ToInt32(reward, 9), Is.EqualTo(65), "the seconds");
        });
    }

    // A console line with no script played starts the run: finish() times it from that line, not from the room's
    // start. A line while a played script runs keeps the Play's start.
    [Test]
    public void Finish_ConsoleRunTimesFromItsFirstLine() {
        Lab();
        now += 600_000;
        Assert.That(room.Execute("x = 1").Status, Is.EqualTo(LabStatus.Ok));
        now += 7_400;
        True("finish('clear') == nil");

        byte[] reward = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.DungeonReward);

        Assert.That(BitConverter.ToInt32(reward, 9), Is.EqualTo(7), "the seconds");
        // The run's state stays open: a second finish is still refused.
        Assert.That(Error("finish('clear')"), Does.Contain("already finished"));
    }

    [Test]
    public void Now_ConsoleLineKeepsThePlayStart() {
        Lab();
        Play("x = 1");
        now += 4_000;
        True("now() == 4");
        now += 1_000;
        True("now() == 5");
    }

    // A kill of a script's npc runs npc_dead and gives nothing in a lab room: no exp, no drop, no quest progress. In a
    // plain field (the mutant: the room without the GameMaker instance) the same kill counts.
    [TestCase(true)]
    [TestCase(false)]
    public void Kill_RunsNpcDeadAndRewardsNothing(bool lab) {
        Lab(gameMaker: lab);
        QuestMetadata data = TestGameSession.QuestData(91000002);
        Quest quest = test.StartQuest(data with {
            Conditions = [new ConditionMetadata(ConditionType.npc, 5, new ConditionMetadata.Parameters(Integers: [Slime]), null)],
        });
        long expBefore = test.Session.Player.Value.Character.Exp;
        Play($"n = spawn({Slime}, -8, -8, 1) dead = nil on('npc_dead', function(h) dead = h end)");
        Kill(ScriptNpcs().Single());
        Tick(100);
        True("dead == n and alive(n) == false");
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(lab ? 0 : 1));
        if (lab) {
            Assert.That(test.Session.Player.Value.Character.Exp, Is.EqualTo(expBefore));
            Assert.That(((System.Collections.ICollection) typeof(FieldManager).GetField("fieldItems", Any)!.GetValue(Field)!).Count, Is.Zero);
        }
    }

    [Test]
    public void ThreeHandlerErrors_StopTheScriptAndClearTheRoom() {
        Lab();
        Play($"spawn({Slime}, -8, -8, 1) on('timer', function() error('broken') end) timer('a', 1) timer('b', 2) timer('c', 3)");
        test.TakeSent();
        Tick(1000);
        Tick(1000);
        Assert.That(room.IsRunning, Is.True);
        Assert.That(Notices(), Does.Contain("[lab] line 1: broken"));
        Tick(1000);
        Assert.That(room.IsRunning, Is.False);
        Assert.That(Notices(), Does.Contain("script stopped after 3 handler errors"));
        Assert.That(room.NpcCount, Is.Zero);
        Field.Scheduler.InvokeAll();
        Assert.That(ScriptNpcs(), Is.Empty);
    }

    [Test]
    public void Play_StartsFromACleanRoom() {
        Lab();
        Play($"""
            x = 1
            spawn({Slime}, -8, -8, 1)
            portal(-9, -9, 1, 'exit')
            cube(50100032, -7, -7, 3)
            box(-9, -9, 1, -8, -8, 2)
            timer('t', 10, true)
            after(5, function() end)
            """);
        Assert.That((room.NpcCount, room.PortalCount, room.BoxCount, room.TimerCount, cubes.Count), Is.EqualTo((1, 1, 1, 2, 1)));
        Play("assert(x == nil)");
        Assert.That((room.NpcCount, room.PortalCount, room.BoxCount, room.TimerCount, cubes.Count), Is.EqualTo((0, 0, 0, 0, 0)));
        Field.Scheduler.InvokeAll();
        Assert.That(ScriptNpcs(), Is.Empty);
        Assert.That(Field.GetPortals().Any(portal => portal.Value.Id >= DesignLabRoom.PortalIdBase), Is.False);
        Assert.That(Field.Timers.Keys.Any(key => key.StartsWith("lab.")), Is.False);
    }

    // The close frees the script's npcs and portals; its cubes stay for the field's cube layer, which closes with the
    // field (no packets to a closing room).
    [Test]
    public void Close_FreesEverythingButTheCubes() {
        Lab();
        Play($"spawn({Slime}, -8, -8, 1) portal(-9, -9, 1, 'exit') cube(50100032, -7, -7, 3)");
        room.Close();
        Assert.That(room.IsRunning, Is.False);
        Assert.That((room.NpcCount, room.PortalCount, cubes.Count), Is.EqualTo((0, 0, 1)));
    }

    [Test]
    public void ConsoleLine_RunsInTheCurrentState() {
        Lab();
        Assert.That(room.Run("left = 3\nlog('ready')").Status, Is.EqualTo(LabStatus.Ok));
        test.TakeSent();
        now += DesignLabRoom.PlayGapMs;
        Assert.That(room.Run("left - 1").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(Notices(), Is.EqualTo("2"));
        now += DesignLabRoom.LineGapMs;
        Assert.That(room.Run("x = 1\n").Status, Is.EqualTo(LabStatus.Ok), "a file");
        True("left == nil");
    }
    #endregion

    #region request
    private static IByteReader Request(string text, short command = UgdHandler.ScriptCommand) {
        var writer = new ByteWriter();
        writer.Write<short>(command);
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        writer.Write<ushort>((ushort) bytes.Length);
        writer.WriteBytes(bytes);
        return new ByteReader(writer.Buffer[..writer.Length], 0);
    }

    [Test]
    public void Request_ReadsTheText() {
        IByteReader packet = Request("spawn(1, 2, 3)\n-- café ★");
        Assert.That(packet.ReadShort(), Is.EqualTo(UgdHandler.ScriptCommand));
        Assert.That(UgdHandler.TryReadText(packet, out string text), Is.True);
        Assert.That(text, Is.EqualTo("spawn(1, 2, 3)\n-- café ★"));

        var shortWriter = new ByteWriter();
        shortWriter.Write<ushort>(10);
        shortWriter.WriteBytes([1, 2, 3]);
        Assert.That(UgdHandler.TryReadText(new ByteReader(shortWriter.Buffer[..shortWriter.Length], 0), out _), Is.False);
    }

    [Test]
    public void Request_OwnerOnlyInTheLab() {
        Lab();
        typeof(FieldManager).GetField("<DesignLab>k__BackingField", Any)!.SetValue(Field, null);
        TestGameSession other = SecondPlayer();
        other.TakeSent();
        UgdHandler.Run(other.Session, "x = 1\n", _ => false);
        Assert.That(Field.DesignLab, Is.Null);
        Assert.That(other.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.Notice), Is.EqualTo(1));

        UgdHandler.Run(test.Session, $"spawn({Slime}, -8, -8, 1)\nx = 1", _ => false);
        Assert.That(Field.DesignLab, Is.Not.Null);
        Assert.That(Field.DesignLab!.NpcCount, Is.EqualTo(1));
        Field.DesignLab.Close();
    }

    [Test]
    public void Request_RefusedOutsideTheLab() {
        Lab(gameMaker: false);
        typeof(FieldManager).GetField("<DesignLab>k__BackingField", Any)!.SetValue(Field, null);
        test.TakeSent();
        UgdHandler.Run(test.Session, "x = 1\n", _ => false);
        Assert.That(Field.DesignLab, Is.Null);
        Assert.That(Notices(), Does.Contain(UgdHandler.Refused));
    }
    #endregion

    #region slime hall
    private const string SlimeHall = """
        -- Slime Hall: a small example dungeon for the Design Lab (our format, not retail)
        local BRICK, GRASS = 50100032, 50100042
        local SLIME, BOSS  = 21000029, 22000321

        -- the hall: a grass floor west of the start floor, brick walls 3 high
        fill(GRASS, -16, -5, 0, -5, -1, 0)
        fill(BRICK, -16, -6, 1, -5, -6, 3)
        fill(BRICK, -16,  0, 1, -5,  0, 3)
        fill(BRICK, -17, -5, 1, -17, -1, 3)       -- back wall

        -- a gate wall at x = -10, removed once the slimes are dead
        local gate = {}
        for y = -5, -1 do
          for z = 1, 3 do gate[#gate + 1] = cube(BRICK, -10, y, z) end
        end

        -- four slimes in front of the gate
        local slimes, left = {}, 0
        for i = 0, 3 do
          slimes[spawn(SLIME, -8, -5 + i, 1, 270)] = true
          left = left + 1
        end

        local boss
        local entry = box(-6, -5, 1, -5, -1, 3)    -- stepping into the hall starts the clock
        local started = false

        on("enter", function(b, p)
          if b ~= entry or started then return end
          started = true
          banner("Clear the hall in 3 minutes!", 3)
          timer("hall", 180, true)
        end)

        on("npc_dead", function(n)
          if slimes[n] then
            slimes[n] = nil
            left = left - 1
            if left == 0 then
              for _, c in ipairs(gate) do uncube(c) end
              say("The gate opens...")
              boss = spawn(BOSS, -14, -3, 1, 270)
              talk(boss, "Who dares enter my hall?", 3)
            end
          elseif n == boss then
            portal(-16, -3, 1, "exit")
            finish("clear", "Slime Hall cleared!")
          end
        end)

        on("timer", function(name)
          if name == "hall" then finish("fail", "Time is up.") end
        end)

        on("player_dead", function(p)
          say("Down! Revive and try again.")
        end)

        log("Slime Hall ready: " .. left .. " slimes, walk west to start.")
        """;

    // The design's example dungeon on the room's cube layer: the hall builds, walking in starts the clock, the four slimes
    // open the gate and bring the boss, whose death opens the exit and shows the clear result.
    [Test]
    public void SlimeHall_Clear() {
        Lab();
        Play(SlimeHall);
        Assert.That(Notices(), Does.Contain("Slime Hall ready: 4 slimes"));
        // 12 x 5 grass + 2 x 12 x 3 side walls + 5 x 3 back wall + 5 x 3 gate.
        Assert.That(cubes.Count, Is.EqualTo(60 + 72 + 15 + 15));
        Assert.That(ScriptNpcs().Select(mob => mob.Value.Id), Is.EqualTo(Enumerable.Repeat(Slime, 4)));

        test.Session.Player.Position = new Vector3(-750, -450, 150);
        Tick(100);
        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.MassiveEvent), Is.EqualTo(1), "the banner");
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.Trigger), Is.EqualTo(1), "the shown timer");
        Assert.That(Field.Timers.ContainsKey("lab.hall"), Is.True);

        foreach (FieldNpc slime in ScriptNpcs()) {
            Kill(slime);
            now += 1000;
        }
        Tick(100);
        Assert.That(cubes.Count, Is.EqualTo(60 + 72 + 15), "the gate is gone");
        Assert.That(Notices(), Does.Contain("The gate opens"));
        FieldNpc boss = Field.Mobs.Values.Single(mob => mob.Value.Id == Boss && !mob.IsDead);
        Assert.That(room.NpcCount, Is.EqualTo(1));

        test.TakeSent();
        Kill(boss);
        Tick(100);
        sent = test.TakeSent();
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon), Is.EqualTo(1), "the clear result");
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.FieldPortal), Is.EqualTo(1), "the exit portal");
        Assert.That(room.Finished, Is.True);
        Assert.That(Field.Timers.ContainsKey("lab.hall"), Is.False);
        Assert.That(test.Session.Player.Value.Character.Exp, Is.Zero);
    }

    [Test]
    public void SlimeHall_TimeRunsOut() {
        Lab();
        Play(SlimeHall);
        test.Session.Player.Position = new Vector3(-750, -450, 150);
        Tick(100);
        test.TakeSent();
        Tick(180_000);
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon), Is.EqualTo(1), "the fail result");
        Assert.That(room.Finished, Is.True);
    }
    #endregion

    #region limits
    // FieldManager.Dispose closes the room on the disposing thread after the field's thread was joined.
    [Test]
    public void Close_FromTheDisposingThreadAfterAPlay() {
        Lab();
        Play($"spawn({Slime}, -8, -8, 1) cube(50100032, -9, -9, 1)");
        Exception? thrown = null;
        var closer = new Thread(() => {
            try {
                room.Close();
            } catch (Exception e) {
                thrown = e;
            }
        });
        closer.Start();
        closer.Join();
        Assert.That(thrown, Is.Null);
        Assert.That(room.IsRunning, Is.False);
        Assert.That(room.NpcCount, Is.Zero);
        Assert.That(cubes.Count, Is.EqualTo(1), "the cube layer closes with the field");
    }

    [Test]
    public void Fill_BoxPastTheCapIsRefusedBeforeItsScan() {
        Lab();
        Play("");
        Assert.That(Error("fill(50100032, -24, -24, 0, 0, 0, 23)"), Does.Contain("fill: A room holds at most 4000 cubes."));
        Assert.That(cubes.Count, Is.Zero);
    }

    // The 4000 cells from (-24, -24, 1) to (-15, -5, 20), and 1000 of them up to z 5.
    private const string FullBox = "50100032, -24, -24, 1, -15, -5, 20", Box1000 = "50100032, -24, -24, 1, -15, -5, 5";

    // A run has 10,000 units: a full fill (8000) and a fill of 1000 cells (2000) fit it exactly, nothing more does.
    [Test]
    public void RoomWork_OneRunHasItsAllowance() {
        Lab();
        // 8000 + 2000 (a fill over placed cells places nothing but pays its box) is the whole 10,000; 2 more is not.
        Play($"fill({FullBox}) a = fill({Box1000}) ok, e = pcall(fill, 50100032, -1, -9, 1, -1, -9, 1)");
        True("a == 0 and not ok and e:find('fill: too much room work in one run', 1, true)");
        Assert.That(cubes.Count, Is.EqualTo(4000));
        // A console line is a new run: uncube_all's 8000 units fit it.
        True("uncube_all() == 4000");
    }

    // The second's allowance (20,000) is not reset by Play: a third full fill in one second is refused.
    [Test]
    public void RoomWork_PlayDoesNotResetTheSecond() {
        Lab();
        Play($"fill({FullBox})");
        Play($"fill({FullBox})");
        // 16,000 + 4000 is the whole 20,000 of the second; 2 more is not.
        Play($"fill({Box1000}) fill({Box1000}) ok, e = pcall(fill, 50100032, -1, -9, 1, -1, -9, 1)");
        True("not ok and e:find('fill: too much room work this second', 1, true)");
        Assert.That(room.Play($"fill({FullBox})").Message, Does.Contain("fill: too much room work this second"));
        now += 1000;
        Play($"fill({FullBox})");
        Assert.That(cubes.Count, Is.EqualTo(4000));
    }

    // Nor the spawn second: a Play right after 10 spawns cannot spawn.
    [Test]
    public void Spawns_PlayDoesNotResetTheSecond() {
        Lab();
        Play($"for i = 1, 10 do spawn({Slime}, i - 11, -8, 1) end");
        Assert.That(room.Play($"spawn({Slime}, -9, -7, 1)").Message, Does.Contain("10 spawns a second"));
    }

    // The reviewer's loop: fill and uncube_all a full box as often as a run lets them: the first fill takes 8000 units
    // and nothing after it fits, so 4000 cubes are placed in all. The script's budget clock is a fake one that does
    // not move, so the run stops on its room work and never on the machine's speed (a wall budget of 1 us holds).
    [Test]
    public void RoomWork_HoldsAFillLoop() {
        Lab(budget: LabBudget.Default with { PlayWallMs = 0.001 }, scriptClock: new FakeTicks());
        Play($"placed = 0 for i = 1, 1000 do local ok, n = pcall(fill, {FullBox}) if ok then placed = placed + n end pcall(uncube_all) end");
        True("placed == 4000");
    }

    // Each handler call is a run of its own; the second is shared: 1000 cells filled and cleared (4000 units) a tick
    // fit 5 ticks of a second.
    [Test]
    public void RoomWork_HandlersShareTheSecond() {
        Lab();
        Play($"n = 0 every(0.1, function() if pcall(fill, {Box1000}) then n = n + 1 end pcall(uncube_all) end)");
        for (int i = 0; i < 10; i++) {
            Tick(100);
        }
        True("n == 5");
        Tick(100);
        True("n == 6");
    }

    // Each call is charged its units (a console line is one run).
    [TestCase("cube(50100032, -8, -9, 1)", DesignLabRoom.CubeUnits)]
    [TestCase("uncube(1)", DesignLabRoom.CubeUnits)]
    [TestCase("uncube_at(-9, -9, 1)", DesignLabRoom.CubeUnits)]
    [TestCase("fill(50100032, -9, -9, 1, -8, -8, 2)", 8 * DesignLabRoom.FillCellUnits)]
    [TestCase("portal(-9, -9, 1, 'exit')", DesignLabRoom.PortalUnits)]
    [TestCase("box(-9, -9, 1, -8, -8, 2)", DesignLabRoom.BoxUnits)]
    [TestCase("move(owner(), -9, -9, 1)", DesignLabRoom.MoveUnits)]
    [TestCase("spawn(21000029, -9, -9, 1)", DesignLabRoom.SpawnUnits)]
    [TestCase("portal_on(portal(-9, -9, 1, 'exit'), false)", DesignLabRoom.PortalUnits + DesignLabRoom.ToggleUnits)]
    [TestCase("timer('t', 5, true)", DesignLabRoom.TimerUnits)]
    [TestCase("timer('t', 5) timer('t', 5, true) timer('t', 6, true)", 2 * DesignLabRoom.TimerUnits)]
    [TestCase("timer('t', 5) timer('t', 6)", 0)]
    public void RoomWork_EachCallIsCharged(string call, int units) {
        Lab();
        Play("cube(50100032, -9, -9, 1)");
        Assert.That(room.Execute(call).Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(room.RunUnits, Is.EqualTo(units));
    }

    // A tick used up by room work (not the script's own time) keeps the rest of its events for the next tick: no
    // stop, no error, nothing lost.
    [Test]
    public void TickUsedUp_KeepsTheEventsForTheNextTick() {
        // A tick of one microsecond: the fill's room work uses it up, the script's few instructions do not.
        Lab(budget: LabBudget.Default with { TickWallMs = 0.001 });
        Play("ran = '' on('timer', function(name) ran = ran .. name if name == 'a' then fill(50100042, -9, -9, 1, -6, -6, 4) end end) timer('a', 1) timer('b', 1)");
        test.TakeSent();
        Tick(1000);
        Assert.That(Notices(), Is.Empty, "no stop, no error");
        True("ran == 'a'");
        test.TakeSent();
        Tick(1000);
        Assert.That(Notices(), Is.Empty, "no stop, no error");
        True("ran == 'ab'");
        Assert.That(room.IsRunning, Is.True);
    }

    // The script's reset, its stop and uncube_all remove only the cubes scripts placed; the owner's own stay, and a
    // script cannot take one away.
    [Test]
    public void HandCubes_StayThroughPlayStopAndUncubeAll() {
        Lab();
        Assert.That(cubes.Place(Cube, -5, -5, 5, 0, 0, out PlotCube? hand), Is.EqualTo(DesignLabCubes.Result.Placed));
        long handId = hand!.Id;
        Play("cube(50100032, -9, -9, 1) on('timer', function() error('broken') end) timer('a', 1) timer('b', 2) timer('c', 3)");
        True($"cube_at(-5, -5, 5) == {handId}");
        True($"uncube({handId}) == nil and uncube_at(-5, -5, 5) == nil");
        Assert.That(Error("cube(50100032, -5, -5, 5)"), Does.Contain("That cell already holds a cube."));
        True($"uncube_all() == 1 and cube_at(-5, -5, 5) == {handId}");
        True("type(cube(50100032, -9, -9, 1)) == 'number'");
        Play("cube(50100032, -8, -9, 1)");
        Assert.That((cubes.Count, cubes.HandleAt(-9, -9, 1)), Is.EqualTo((2, (long?) null)), "Play cleared the script's cube");
        Play("cube(50100032, -7, -9, 1) on('timer', function() error('broken') end) timer('a', 1) timer('b', 2) timer('c', 3)");
        for (int i = 0; i < 3; i++) {
            Tick(1000);
        }
        Assert.That(room.IsRunning, Is.False);
        Assert.That((cubes.Count, cubes.HandleAt(-5, -5, 5)), Is.EqualTo((1, (long?) handId)), "the stop cleared only the script's");
    }

    // The reviewer's loops: a million box fills in a Play and in a handler end near their time budgets.
    [Test]
    public void FillLoop_EndsWithinThePlayTime() {
        // The least of three plays: one preempted run on a loaded machine is not the room's time. A play stops at its
        // wall time or, on a fast run, at its instruction budget first.
        Lab();
        var watch = new Stopwatch();
        long least = long.MaxValue;
        for (int i = 0; i < 3; i++) {
            watch.Restart();
            LabResult result = room.Play("for i = 1, 1000000 do pcall(fill, 50100032, -24, -24, 0, 0, 0, 23) end\n");
            least = Math.Min(least, watch.ElapsedMilliseconds);
            Assert.That(result.Status, Is.EqualTo(LabStatus.Stopped), result.Message);
            Assert.That(result.Stop, Is.AnyOf(LabStop.WallTime, LabStop.Instructions), result.Message);
        }
        Assert.That(least, Is.LessThan(150));
    }

    [Test]
    public void FillLoop_EndsWithinTheTickTime() {
        // The handler's refused fills run until the time check after a host call stops it (no hit). The time is the
        // thread's own work, as another process on the processor is not the room's time, and the least of three
        // rooms: a slow refuse path makes all three slow.
        Lab();
        double least = double.MaxValue;
        for (int i = 0; i < 3; i++) {
            Tick(1000);
            Play($"fill({FullBox}) every(0.1, function() for i = 1, 1000000 do pcall(fill, {FullBox}) end end)");
            WorkTime work = WorkTime.Start();
            Tick(100);
            least = Math.Min(least, work.ElapsedMs);
            Assert.That(room.IsRunning, Is.False, "the handler was stopped");
        }
        Assert.That(least, Is.LessThan(20));
    }

    // The same loop on a clock that moves 2 us each time it is read, so the tick's 2 ms are 1000 reads: the first
    // look after a refused fill past them stops the handler, not the hook some fills later.
    [Test]
    public void FillLoop_StopsAtTheFirstCallPastTheTickTime() {
        var clock = new FakeTicks { StepMs = 0.002 };
        Lab(scriptClock: clock);
        Tick(1000);
        Play($"fill({FullBox}) every(0.1, function() for i = 1, 1000000 do pcall(fill, {FullBox}) end end)");
        int before = clock.Reads;
        Tick(100);
        Assert.That(room.IsRunning, Is.False, "the handler was stopped");
        Assert.That(clock.Reads - before, Is.InRange(1000, 1006));
    }

    // Twenty handlers of twenty refused fills each (a box past the cube cap, refused before any work): a refused
    // call draws no units, but its time is the room's, so the later handlers of a tick wait for the next tick, and
    // the room tick stays near the tick budget plus one call. With the time of refused calls left out, all twenty
    // ran every tick whatever they cost. The tick budget is a quarter of the default here, so the refused calls of
    // one tick pass it on any machine; each handler stays under two hook periods of work, so none is stopped.
    [Test]
    public void RefusedFills_WaitForTheNextTick() {
        LabBudget budget = LabBudget.Default with { TickWallMs = 0.5 };
        Lab(budget: budget);
        Play("runs = 0 for h = 1, 20 do every(0.1, function() runs = runs + 1 for i = 1, 20 do pcall(fill, 50100032, -24, -24, 1, -15, -5, 21) end end) end");
        True("not pcall(fill, 50100032, -24, -24, 1, -15, -5, 21)");
        test.TakeSent();
        Tick(100);
        var watch = new Stopwatch();
        var times = new List<double>();
        const int ticks = 30;
        for (int i = 0; i < ticks; i++) {
            watch.Restart();
            Tick(100);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        double median = times[times.Count / 2];
        TestContext.Out.WriteLine($"room tick median {median:0.00} ms, worst {times[^1]:0.00} ms");
        Assert.That(Notices(), Is.Empty, "no stop, no error");
        Assert.That(room.IsRunning, Is.True);
        True($"runs >= {ticks + 1} and runs < {(ticks + 1) * 20}");
        Assert.That(median, Is.LessThan(budget.TickWallMs + 2), "one tick plus one call");
    }

    [Test]
    public void Requests_ArePaced() {
        Lab();
        Assert.That(room.Run("x = 1\n").Status, Is.EqualTo(LabStatus.Ok));
        test.TakeSent();
        int ran = Enumerable.Range(0, 20).Count(i => room.Run($"x = {i + 2}").Status == LabStatus.Ok);
        Assert.That(ran, Is.Zero, "a Play holds requests for PlayGapMs");
        Assert.That(Notices(), Is.EqualTo("[lab] too fast: wait a moment and send it again"), "one note a second");
        // The numbers themselves (2 s after a Play, 200 ms after a line), not the constants, so a changed gap fails.
        now += 1999;
        Assert.That(room.Run("x = 30").Status, Is.EqualTo(LabStatus.Error));
        now += 1;
        Assert.That(room.Run("x = 31").Status, Is.EqualTo(LabStatus.Ok));
        Assert.That(room.Run("x = 32").Status, Is.EqualTo(LabStatus.Error), "a line holds requests for LineGapMs");
        now += 199;
        Assert.That(room.Run("x = 33").Status, Is.EqualTo(LabStatus.Error));
        now += 1;
        Assert.That(room.Run("x = 34").Status, Is.EqualTo(LabStatus.Ok));
        True("x == 34");
    }

    // A request that ran t ms holds the next for 4 t, when that is longer than its gap: here each run measures 700 ms.
    [Test]
    public void Requests_WaitFourTimesTheirRunTime() {
        Lab().RunClock = new FakeTicks { StepMs = 700 };
        Assert.That(room.Run("x = 1\n").Status, Is.EqualTo(LabStatus.Ok));
        now += 2799;
        Assert.That(room.Run("x = 2").Status, Is.EqualTo(LabStatus.Error));
        now += 1;
        Assert.That(room.Run("x = 3").Status, Is.EqualTo(LabStatus.Ok));
    }

    // Every shown markup text (notice, caption, balloon, log, error) reaches the client encoded once; a banner is plain
    // text, sent as typed.
    [Test]
    public void ShownText_IsEncodedOnce() {
        Lab();
        Play($"n = spawn({Slime}, -8, -8, 1) say('<b>1 &') banner('2 &', 3) caption('<b>3 &', '<b>4 &', 3) " +
            "talk(n, '<b>5 &', 3) log('<b>6 &')");
        room.Execute("error('<b>7 &', 0)");
        List<byte[]> sent = test.TakeSent().ToList();
        bool Has(string text) {
            byte[] utf16 = Encoding.Unicode.GetBytes(text);
            return sent.Any(packet => packet.AsSpan().IndexOf(utf16) >= 0);
        }
        Assert.Multiple(() => {
            foreach (int i in new[] { 1, 3, 4, 5, 6, 7 }) {
                Assert.That(Has($"&lt;b&gt;{i} &amp;"), Is.True, $"text {i} encoded");
            }
            Assert.That(Has("2 &") && !Has("2 &amp;"), Is.True, "the banner as typed");
            Assert.That(Has("<b>"), Is.False, "no raw tag");
            Assert.That(Has("&amp;lt;"), Is.False, "nothing encoded twice");
        });
    }

    // Portal ids take the lowest free slot of 20, so they stay in PortalIdBase + 1..20 however many were made.
    [Test]
    public void PortalIds_TakeFreeSlots() {
        Lab();
        for (int round = 0; round < 3; round++) {
            Play("for i = 1, 20 do portal(i - 21, -9, 1, 'exit') end");
        }
        int[] ids = Field.GetPortals().Where(portal => portal.Value.Id >= DesignLabRoom.PortalIdBase)
            .Select(portal => portal.Value.Id - DesignLabRoom.PortalIdBase).OrderBy(id => id).ToArray();
        Assert.That(ids, Is.EqualTo(Enumerable.Range(1, 20).ToArray()));
    }
    #endregion
}
