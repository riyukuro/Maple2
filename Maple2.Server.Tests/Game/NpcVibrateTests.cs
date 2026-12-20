using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game;

// An npc's attack with a broken offence sends Vibrate for the vibrate objects its area meets (FieldManager.VibrateAttack,
// VibrateRules.Met). The client never sends it for an npc's cast, so without these the object never breaks: GitHub
// issue #190, where Pamokan's 50100869 in Ignicore (02000317) breaks the wall to the boss's second arena.
[NonParallelizable]
public class NpcVibrateTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_F"];
    private static readonly Dictionary<string, (string Name, float Time)[]> Keys = new() {
        ["Attack_01_F"] = [("p0", 0.5f), ("end", 1.2f)],
    };

    private static FieldVibrateEntity Object(string id, Vector3 position, Vector3 size, int hideGroup = 0, Vector3 rotation = default) =>
        new(new FieldEntityId(1, 2, id), position, rotation, 1, new BoundingBox3(), BreakDefense: 80, BreakTick: 6000, VibrateIndex: 0,
            HideGroupId: hideGroup, MaterialTag: "stone", ShapeDimensions: size);

    // A square area of the given side around a point, from z to z + height.
    private static Prism Area(float x, float y, float z, float side = 20, float height = 10) =>
        new(new Rectangle(new Vector2(x, y), side, side, 0), z, height);

    private static readonly SkillMetadataRange BoxRange = new(SkillRegion.Box, 300, 150, 450, 0, 0, default, default, IncludeCasterType.Exclude,
        ApplyTargetType.Hostile, SkillTargetType.None);

    // The box stands on the object's position: half its size each way along x and y, its size up along z. The client's
    // own tag box (its size each way along x and z) would also meet the two areas below and beside it.
    [Test]
    public void ObjectBox_StandsOnTheObjectsPosition() {
        FieldVibrateEntity wall = Object("wall", Vector3.Zero, new Vector3(100, 100, 200));
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(wall, Area(0, 0, 150), BoxRange), Is.True, "inside, above its base");
            Assert.That(VibrateRules.Meets(wall, Area(0, 0, -60), BoxRange), Is.False, "below its base");
            Assert.That(VibrateRules.Meets(wall, Area(80, 0, 50), BoxRange), Is.False, "beyond half its size along x");
            Assert.That(VibrateRules.Meets(wall, Area(0, 80, 50), BoxRange), Is.False, "beyond half its size along y");
            Assert.That(VibrateRules.Meets(wall, Area(55, 0, 50), BoxRange), Is.True, "overlapping its side");
        });
    }

    // A long object turned a quarter about z lies along y.
    [Test]
    public void ObjectBox_TurnsWithTheObjectsRotation() {
        FieldVibrateEntity beam = Object("beam", Vector3.Zero, new Vector3(400, 20, 100), rotation: new Vector3(0, 0, 90));
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(beam, Area(0, 150, 50), BoxRange), Is.True);
            Assert.That(VibrateRules.Meets(beam, Area(150, 0, 50), BoxRange), Is.False);
        });
    }

    // An object's box turns about x, then about y the other way round, then about z (VibrateRules.ObjectShape): the
    // official server's sends for the tilted objects (KR 50100749 on 02000332, GMS2 49003001 on 52000067) match this
    // box. Tilted 90 about x and turned 90 about z, its 400 along y stands up along z (-200 to 200), its 50 high lies
    // along x (0 to 50) and its 100 along x lies along y. Before, it lay flat: 400 along x, from 0 to 50 up.
    [Test]
    public void ObjectBox_TiltsBeforeItTurns() {
        FieldVibrateEntity plank = Object("plank", Vector3.Zero, new Vector3(100, 400, 50), rotation: new Vector3(90, 0, 90));
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(plank, Area(25, 0, 150), BoxRange), Is.True, "up along z");
            Assert.That(VibrateRules.Meets(plank, Area(25, 0, -190), BoxRange), Is.True, "down along z");
            Assert.That(VibrateRules.Meets(plank, Area(150, -25, 0), BoxRange), Is.False, "not along x");
            Assert.That(VibrateRules.Meets(plank, Area(-40, 0, 0), BoxRange), Is.False, "its height lies along +x");
        });
    }

    // Its turn about y goes the other way round: tilted 90 about y and turned 90 about z, its 400 along y lies along x
    // (-200 to 200), its 50 high lies along -y (-50 to 0) and its 100 along x stands from -50 to 50 up. Turning about
    // y the same way round as about x puts its height along +y (GMS2 49003001 on 52000067: 116 of the sent objects
    // missed before, 21 now).
    [Test]
    public void ObjectBox_TurnsAboutYTheOtherWayRound() {
        FieldVibrateEntity plank = Object("plank", Vector3.Zero, new Vector3(100, 400, 50), rotation: new Vector3(0, 90, 90));
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(plank, Area(150, -25, -40), BoxRange), Is.True, "along x, below its position");
            Assert.That(VibrateRules.Meets(plank, Area(0, 30, 0), BoxRange), Is.False, "its height lies along -y");
            Assert.That(VibrateRules.Meets(plank, Area(0, -30, 0), BoxRange), Is.True, "its height lies along -y");
        });
    }

    // An object of no size has no box: the area meets it when it holds the object's position.
    [Test]
    public void ObjectOfNoSize_IsMetWhenTheAreaHoldsItsPosition() {
        FieldVibrateEntity stone = Object("stone", new Vector3(500, 0, 0), Vector3.Zero);
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(stone, Area(500, 0, -5), BoxRange), Is.True);
            Assert.That(VibrateRules.Meets(stone, Area(530, 0, -5), BoxRange), Is.False);
        });
    }

    [Test]
    public void RangeOfNoShape_MeetsNothing() {
        FieldVibrateEntity wall = Object("wall", Vector3.Zero, new Vector3(100, 100, 200));
        Assert.That(VibrateRules.Meets(wall, Area(0, 0, 150), BoxRange with { Type = SkillRegion.None }), Is.False);
    }

    // Met skips a hidden group's object and one too far for the area to reach.
    [Test]
    public void Met_SkipsHiddenAndFarObjects() {
        FieldVibrateEntity[] objects = [
            Object("near", Vector3.Zero, new Vector3(100, 100, 200)),
            Object("hidden", Vector3.Zero, new Vector3(100, 100, 200), hideGroup: 1),
            Object("far", new Vector3(0, 9000, 0), new Vector3(100, 100, 200)),
        ];
        List<FieldVibrateEntity> met = VibrateRules.Met(objects, Area(0, 0, 150), BoxRange, id => id == "hidden");
        Assert.That(met.Select(vibrate => vibrate.Id.Id), Is.EqualTo(new[] { "near" }));
    }

    // Each object takes its own vibrate index, as the map loader gives them.
    private void PlaceObjects(params FieldVibrateEntity[] objects) {
        objects = objects.Select((vibrate, index) => vibrate with { VibrateIndex = index }).ToArray();
        var structure = new FieldAccelerationStructure();
        structure.AddEntities(new Dictionary<Vector3S, List<FieldEntity>>(), new Vector3S(short.MaxValue, 0, 0),
            new Vector3S(0, 0, 0), objects.ToList<FieldEntity>(), objects.Length);
        typeof(FieldManager).GetField("<AccelerationStructure>k__BackingField", Any)!.SetValue(Field, structure);
        typeof(FieldManager).GetField("<Vibrate>k__BackingField", Any)!.SetValue(Field, new AiVibrate(objects));
    }

    // The skill with its one attack's broken offence.
    private static SkillMetadata Breaking(int id, int offence) {
        SkillMetadata skill = Skill(id, ("Attack_01_F", "p0"));
        SkillMetadataMotion motion = skill.Data.Motions[0];
        return skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { BrokenOffence = offence }] }] },
        };
    }

    private static bool Names(byte[] packet, string id) {
        byte[] name = Encoding.ASCII.GetBytes(id);
        return packet.AsSpan().IndexOf(name) >= 0;
    }

    // The npc's attack point sends one Vibrate per object its area meets: the object standing at the npc, not the far
    // one, not the hidden group's.
    [Test]
    public void NpcAttack_SendsVibrateForTheObjectsItsAreaMeets() {
        StartCaster(Rig, Keys, Breaking(50100869, 95));
        PlaceObjects(
            Object("near", npc.Position, new Vector3(150, 150, 300)),
            Object("hidden", npc.Position, new Vector3(150, 150, 300), hideGroup: 1),
            Object("far", npc.Position + new Vector3(0, 9000, 0), new Vector3(150, 150, 300)));
        Cast(50100869);
        test.TakeSent();

        npc.MovementState.StateSkillEvent("p0");

        Assert.That(Sent(SendOp.Vibrate, out List<byte[]> packets), Is.EqualTo(1));
        Assert.That(Names(packets[0], "near"), Is.True);
    }

    // An attack that does not break (offence 0) sends none.
    [Test]
    public void NpcAttackWithoutOffence_SendsNoVibrate() {
        StartCaster(Rig, Keys, Breaking(50100870, 0));
        PlaceObjects(Object("near", npc.Position, new Vector3(150, 150, 300)));
        Cast(50100870);
        test.TakeSent();

        npc.MovementState.StateSkillEvent("p0");

        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0));
    }

    // An object flat along a side has a footprint of two points (a segment) or one (a point), not a polygon: an area
    // meets it when it reaches the segment or the point, of any area shape.
    [TestCase(SkillRegion.Box)]
    [TestCase(SkillRegion.Cylinder)]
    public void FlatObject_IsMetAsASegmentOrAPoint(SkillRegion shape) {
        FieldVibrateEntity panel = Object("panel", Vector3.Zero, new Vector3(100, 0, 200));
        FieldVibrateEntity post = Object("post", Vector3.Zero, new Vector3(0, 0, 200));
        Prism At(float x, float y) => shape == SkillRegion.Box ? Area(x, y, 100) : new Prism(new Circle(new Vector2(x, y), 10), 100, 10);
        Assert.Multiple(() => {
            Assert.That(VibrateRules.Meets(panel, At(45, 0), BoxRange), Is.True, "on the segment");
            Assert.That(VibrateRules.Meets(panel, At(0, 40), BoxRange), Is.False, "beside the segment");
            Assert.That(VibrateRules.Meets(panel, At(80, 0), BoxRange), Is.False, "past its end");
            Assert.That(VibrateRules.Meets(post, At(5, 5), BoxRange), Is.True, "on the point");
            Assert.That(VibrateRules.Meets(post, At(30, 0), BoxRange), Is.False, "beside the point");
        });
    }

    // The packet of an npc's attack: mode 1, the object, the cast's uid, skill and level, motion and attack point 0,
    // the caster's position, no bone and flag 0.
    [Test]
    public void NpcAttack_VibrateCarriesTheCast() {
        SkillMetadata skill = Breaking(50100869, 95);
        StartCaster(Rig, Keys, skill);
        PlaceObjects(Object("near", npc.Position, new Vector3(150, 150, 300)));
        SkillRecord cast = CastOf(skill);

        npc.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Sent(SendOp.Vibrate, out List<byte[]> packets), Is.EqualTo(1));
        var reader = new ByteReader(packets[0], 0);
        reader.ReadShort(); // opcode
        Assert.Multiple(() => {
            Assert.That(reader.ReadByte(), Is.EqualTo(1), "mode");
            Assert.That(reader.ReadString(), Is.EqualTo("near"));
            Assert.That(reader.ReadLong(), Is.EqualTo(501), "cast uid");
            Assert.That(reader.ReadInt(), Is.EqualTo(50100869));
            Assert.That(reader.ReadShort(), Is.EqualTo(1), "level");
            Assert.That(reader.ReadByte(), Is.EqualTo(0), "motion point");
            Assert.That(reader.ReadByte(), Is.EqualTo(0), "attack point");
            Assert.That(reader.Read<Vector3S>(), Is.EqualTo((Vector3S) npc.Position));
            reader.ReadInt(); // tick
            Assert.That(reader.ReadString(), Is.EqualTo(""), "bone");
            Assert.That(reader.ReadByte(), Is.EqualTo(0), "flag");
            Assert.That(reader.Available, Is.EqualTo(0));
        });
    }

    private SkillRecord CastOf(SkillMetadata skill) {
        var cast = new SkillRecord(skill, 501, npc);
        Assert.That(cast.TrySetMotionPoint(0), Is.True);
        return cast;
    }

    // The skill with its one attack's broken offence and the given range.
    private static SkillMetadata Breaking(int id, int offence, SkillMetadataRange range) {
        SkillMetadata skill = Breaking(id, offence);
        SkillMetadataMotion motion = skill.Data.Motions[0];
        return skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { Range = range }] }] },
        };
    }

    private static SkillMetadataRange Cylinder(float radius) =>
        BoxRange with { Type = SkillRegion.Cylinder, Distance = radius, Height = 300 };

    // A region of one fire at the points, cast by the caster; fired.
    private void FireRegion(IActor caster, SkillMetadata skill, params Vector3[] points) {
        var region = new FieldSkill(Field, 905, caster, skill, 100, 1, points) { Position = points[0] };
        test.TakeSent();
        region.Update(Field.FieldTick + 100);
        Assert.That(region.FireCount, Is.EqualTo(0), "fired");
    }

    private static List<string> Named(List<byte[]> packets, params string[] ids) =>
        ids.Where(id => packets.Any(packet => Names(packet, id))).ToList();

    // An npc's region sends one Vibrate per object any of its points' areas meets: each point's object, the object
    // two areas meet once, not the hidden group's or the one between them.
    [Test]
    public void NpcRegion_SendsVibrateForTheObjectsItsPointsMeet() {
        SkillMetadata skill = Breaking(50100869, 95, Cylinder(150));
        StartCaster(Rig, Keys, skill);
        PlaceObjects(
            Object("first", new Vector3(0, 3000, 0), new Vector3(50, 50, 200)),
            Object("second", new Vector3(1000, 3000, 0), new Vector3(50, 50, 200)),
            Object("shared", new Vector3(500, 3100, 0), new Vector3(1100, 50, 200)),
            Object("between", new Vector3(500, 3000, 0), new Vector3(50, 50, 200)),
            Object("hidden", new Vector3(0, 3000, 0), new Vector3(50, 50, 200), hideGroup: 1));

        FireRegion(npc, skill, new Vector3(0, 3000, 0), new Vector3(1000, 3000, 0));

        Assert.That(Sent(SendOp.Vibrate, out List<byte[]> packets), Is.EqualTo(3));
        Assert.That(Named(packets, "first", "second", "shared", "between", "hidden"), Is.EqualTo(new[] { "first", "second", "shared" }));
    }

    // A hole cylinder's area is its ring: an object in its hole is not met, one on the ring is.
    [Test]
    public void NpcRegion_HoleCylinderMeetsTheRingOnly() {
        SkillMetadata skill = Breaking(50100869, 95, BoxRange with { Type = SkillRegion.HoleCylinder, Width = 150, EndWidth = 400, Height = 300 });
        StartCaster(Rig, Keys, skill);
        PlaceObjects(
            Object("hole", new Vector3(0, 3000, 0), new Vector3(50, 50, 200)),
            Object("ring", new Vector3(300, 3000, 0), new Vector3(50, 50, 200)),
            Object("outside", new Vector3(600, 3000, 0), new Vector3(50, 50, 200)));

        FireRegion(npc, skill, new Vector3(0, 3000, 0));

        Assert.That(Sent(SendOp.Vibrate, out List<byte[]> packets), Is.EqualTo(1));
        Assert.That(Names(packets[0], "ring"), Is.True);
    }

    // A player's region sends none: its client tags the objects itself (VibrateHandler).
    [Test]
    public void PlayerRegion_SendsNoVibrate() {
        SkillMetadata skill = Breaking(50100869, 95, Cylinder(150));
        StartCaster(Rig, Keys, skill);
        PlaceObjects(Object("first", new Vector3(0, 3000, 0), new Vector3(50, 50, 200)));

        FireRegion(test.Session.Player, skill, new Vector3(0, 3000, 0));

        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0));
    }

    private const int PathId = 49200001;

    // A straight path along the cast direction, 80 up, with no delay.
    private static MagicPath Path(float distance, float velocity) {
        return new MagicPath(Align: false, AlignHeight: 0, Rotate: true, IgnoreAdjust: false, ExplosionByDestroy: true,
            CatmullRom: false, IgnorePhysXTestInitPosition: false, IgnoreCancelAtSpawnTime: false,
            Direction: new Vector3(0, 1, 0), FireOffset: new Vector3(0, 0, 80), FireFixed: default, ControlValue0: default,
            ControlValue1: default, ControlEndOffsetValue: default, TraceTargetOffset: false, TraceTargetDuration: 0,
            Velocity: velocity, Distance: distance, RotateZDegree: 0, LifeTime: 0, DelayTime: 0, SpawnTime: 0,
            DestroyTime: 0.1f, ControlRate: 0, LookAtType: 0, PiercingAttackInterval: 0, PiercingAttackMaxTargetCount: 0,
            NonTargetMoveDistance: 0, MoveEndHoldDuration: 0);
    }

    // An overlap arrow with a 280 x 50 x 125 box that pierces (KR 49200001): its shots are swept.
    private static readonly SkillMetadataArrow Wave = new(Overlap: true, Explosion: false, RayPhysXTest: false,
        NonTarget: SkillTargetType.Owner, BounceType: BounceType.Pierce, BounceCount: 50, BounceRadius: 0, BounceOverlap: false,
        Collision: new Vector3(280, 50, 125), CollisionAdd: new Vector3(0, -25, 50), RayType: 0);

    // A swept shot sends nothing for the area at the caster when the cast fires (the object beside the caster in its
    // range), and one Vibrate for the object it passes on its flight, once though several steps meet it.
    [Test]
    public void SweptShot_SendsVibrateAlongItsFlightOnce() {
        SkillMetadata skill = Breaking(50100869, 95, Cylinder(300));
        SkillMetadataMotion motion = skill.Data.Motions[0];
        skill = skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { MagicPathId = PathId, Arrow = Wave }] }] },
        };
        StartCaster(Rig, Keys, skill);
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [PathId] = [Path(700, 5000)] }));
        Vector3 at = npc.Position;
        PlaceObjects(
            Object("beside", at + new Vector3(0, 250, 0), new Vector3(100, 100, 300)),
            Object("passed", at + new Vector3(-500, 0, 0), new Vector3(300, 300, 300)));
        SkillRecord cast = CastOf(skill);
        cast.Direction = new Vector3(-1, 0, 0);
        test.TakeSent();

        npc.SkillState.SkillCastAttack(cast, 0, []);
        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0), "nothing when the cast fires");

        var packets = new List<byte[]>();
        long until = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            Sent(SendOp.Vibrate, out List<byte[]> sent);
            packets.AddRange(sent);
            System.Threading.Thread.Sleep(10);
        }
        Assert.That(packets, Has.Count.EqualTo(1));
        Assert.That(Names(packets[0], "passed"), Is.True);
    }

    // A shot that is not swept (its path bends) still sends the area at the caster when the cast fires, and its flight
    // tags the objects its arrow box meets along the client's curve, each object once per cast: the official server
    // sent Vibrates for such shots from points along their arc (GMS2 50000222), not only from the caster. The offence
    // only shakes (80, not above the defence 80), so no broken window holds the object beside the caster: the cast's
    // own set keeps its flight from sending it again.
    private void CurvedShot(bool withDirection) {
        SkillMetadata skill = Breaking(50100869, 80, Cylinder(300));
        SkillMetadataMotion motion = skill.Data.Motions[0];
        skill = skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { MagicPathId = PathId, Arrow = Wave }] }] },
        };
        StartCaster(Rig, Keys, skill);
        // Up 500 at the middle of the line: the shot is 330 up halfway, 80 at both ends.
        var bend = new Vector3(0, 0.5f, 500);
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> {
            [PathId] = [Path(1000, 2000) with { ControlValue0 = bend, ControlValue1 = bend }],
        }));
        Vector3 at = npc.Position;
        PlaceObjects(
            Object("beside", at + new Vector3(-200, 0, 0), new Vector3(100, 100, 600)),
            Object("arc", at + new Vector3(-500, 0, 300), new Vector3(100, 100, 100)));
        SkillRecord cast = CastOf(skill);
        if (withDirection) {
            cast.Direction = new Vector3(-1, 0, 0);
        } else {
            npc.Rotation = new Vector3(0, 0, 270);
        }
        test.TakeSent();

        npc.SkillState.SkillCastAttack(cast, 0, []);
        Assert.That(Sent(SendOp.Vibrate, out List<byte[]> fired), Is.EqualTo(1), "the area at the caster");
        Assert.That(Names(fired[0], "beside"), Is.True);

        var packets = new List<byte[]>();
        long until = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            Sent(SendOp.Vibrate, out List<byte[]> sent);
            packets.AddRange(sent);
            System.Threading.Thread.Sleep(10);
        }
        Assert.That(packets, Has.Count.EqualTo(1), "the flight sends the object beside the caster nothing more");
        Assert.That(Names(packets[0], "arc"), Is.True);
    }

    [Test]
    public void CurvedShot_TagsObjectsAlongItsArcOnce() => CurvedShot(withDirection: true);

    // A cast without a direction (no target) flies along the caster's facing (270: forward (-1, 0)).
    [Test]
    public void CurvedShotWithoutADirection_FliesAlongTheCastersFacing() => CurvedShot(withDirection: false);

    // A curved shot at a target its attack hits flies to the target and ends there, as a swept one does, though its
    // record names no target (an arrow whose nonTarget is the owner, as GMS2 50000222's): it tags the object on its
    // arc before the target, never the one past it that its full distance would reach. The official server sent
    // nothing past a shot's hit point (GMS2 50000222 on 52000068: each shot's objects end at its hit point); before,
    // the flight ran the path's whole distance along the caster's facing. The range takes the player below the
    // objects, so the area at the caster meets neither.
    [Test]
    public void CurvedShotAtATarget_EndsAtTheTarget() {
        SkillMetadata skill = Breaking(50100869, 80, Cylinder(650) with { Height = 150 });
        SkillMetadataMotion motion = skill.Data.Motions[0];
        skill = skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { MagicPathId = PathId, Arrow = Wave }] }] },
        };
        StartCaster(Rig, Keys, skill);
        var bend = new Vector3(0, 0.5f, 500);
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> {
            [PathId] = [Path(1000, 2000) with { ControlValue0 = bend, ControlValue1 = bend }],
        }));
        Vector3 at = npc.Position;
        test.Session.Player.Position = at + new Vector3(-600, 0, 0);
        PlaceObjects(
            Object("before", at + new Vector3(-450, 0, 250), new Vector3(100, 100, 100)),
            Object("past", at + new Vector3(-900, 0, 0), new Vector3(100, 100, 300)));
        SkillRecord cast = CastOf(skill);
        cast.Direction = new Vector3(-1, 0, 0);
        test.TakeSent();

        npc.SkillState.SkillCastAttack(cast, 0, [test.Session.Player]);
        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0), "nothing at the caster");

        var packets = new List<byte[]>();
        long until = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            Sent(SendOp.Vibrate, out List<byte[]> sent);
            packets.AddRange(sent);
            System.Threading.Thread.Sleep(10);
        }
        Assert.That(Named(packets, "before", "past"), Is.EqualTo(new[] { "before" }));
    }

    // A cast that can break no object flies no tags: on a map without objects, and for an attack without a broken
    // offence, the curved shot schedules no flight (the cast with an object to break schedules one more task).
    [Test]
    public void CurvedShotThatCanBreakNothing_FliesNoTags() {
        SkillMetadata Curved(int id, int offence) {
            SkillMetadata skill = Breaking(id, offence, Cylinder(300));
            SkillMetadataMotion motion = skill.Data.Motions[0];
            return skill with {
                Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { MagicPathId = PathId, Arrow = Wave }] }] },
            };
        }
        SkillMetadata breaks = Curved(50100869, 80);
        SkillMetadata shakesNot = Curved(50100868, 0);
        StartCaster(Rig, Keys, breaks, shakesNot);
        var bend = new Vector3(0, 0.5f, 500);
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> {
            [PathId] = [Path(1000, 2000) with { ControlValue0 = bend, ControlValue1 = bend }],
        }));

        int Scheduled(SkillMetadata skill) {
            SkillRecord cast = CastOf(skill);
            cast.Direction = new Vector3(-1, 0, 0);
            Field.Scheduler.Clear();
            npc.SkillState.SkillCastAttack(cast, 0, []);
            int count = Field.Scheduler.Count;
            Field.Scheduler.Clear();
            return count;
        }

        PlaceObjects(Object("far", npc.Position + new Vector3(5000, 3000, 0), new Vector3(100, 100, 100)));
        int breaking = Scheduled(breaks);
        Assert.That(Scheduled(shakesNot), Is.EqualTo(breaking - 1), "no broken offence");
        PlaceObjects();
        Assert.That(Scheduled(breaks), Is.EqualTo(breaking - 1), "a map without objects");
    }

    // A curved shot at a target past its path's distance flies its curve to the target: the curve's control point and
    // time come from the target, not from the path's own end (a shorter curve would end short of it).
    [Test]
    public void CurvedShotAtATargetPastItsDistance_ReachesIt() {
        SkillMetadata skill = Breaking(50100869, 80, Cylinder(650) with { Height = 150 });
        SkillMetadataMotion motion = skill.Data.Motions[0];
        skill = skill with {
            Data = skill.Data with { Motions = [motion with { Attacks = [motion.Attacks[0] with { MagicPathId = PathId, Arrow = Wave }] }] },
        };
        StartCaster(Rig, Keys, skill);
        var bend = new Vector3(0, 0.5f, 500);
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> {
            [PathId] = [Path(450, 2000) with { ControlValue0 = bend, ControlValue1 = bend }],
        }));
        Vector3 at = npc.Position;
        test.Session.Player.Position = at + new Vector3(-600, 0, 0);
        PlaceObjects(
            Object("beyond", at + new Vector3(-620, 0, 200), new Vector3(20, 100, 100)));
        SkillRecord cast = CastOf(skill);
        cast.Direction = new Vector3(-1, 0, 0);
        test.TakeSent();

        npc.SkillState.SkillCastAttack(cast, 0, [test.Session.Player]);
        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0), "nothing at the caster");

        var packets = new List<byte[]>();
        long until = Environment.TickCount64 + 1000;
        while (Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            Sent(SendOp.Vibrate, out List<byte[]> sent);
            packets.AddRange(sent);
            System.Threading.Thread.Sleep(10);
        }
        Assert.That(Named(packets, "beyond"), Is.EqualTo(new[] { "beyond" }));
    }

    // The attack point at the tick: the npc's attack area at its place, as SkillState sends it; the Vibrates it sent.
    private int AttackAt(SkillMetadata skill, long tick) {
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
        SkillRecord cast = CastOf(skill);
        Assert.That(cast.TrySetAttackPoint(0), Is.True);
        Field.VibrateAttack(cast, cast.Attack.GetPrism(npc.Position, npc.Rotation.Z));
        return Sent(SendOp.Vibrate, out _);
    }

    // An attack that breaks an object (offence 95 above its defence 80, brokenTick 6000, resetTimer 4000) sends it
    // nothing more until it stands again, 6000 + 4000 ms later (BreakTick + ResetTimer; the client's own 3000 ms floor
    // is below BreakTick here): the client holds it that long (CEntityVibrator::Update) and the official server sent a
    // broken object no second Vibrate inside that window (KMS 2525 official server packet logs). Before, every attack point that met the broken object sent it one again.
    [Test]
    public void NpcAttack_SendsNothingToABrokenObjectUntilItStands() {
        SkillMetadata skill = Breaking(50100748, 95);
        StartCaster(Rig, Keys, skill);
        PlaceObjects(Object("pillar", npc.Position, new Vector3(150, 150, 300)) with { ResetTimer = 4000 });
        long start = Field.FieldTick;
        Assert.Multiple(() => {
            Assert.That(AttackAt(skill, start), Is.EqualTo(1), "breaks it");
            Assert.That(AttackAt(skill, start + 9999), Is.EqualTo(0), "still broken");
            Assert.That(AttackAt(skill, start + 10000), Is.EqualTo(1), "stands again");
            Assert.That(AttackAt(skill, start + 10001), Is.EqualTo(0), "broken again by that one");
        });
    }

    // An attack whose offence is not above the object's defence only shakes it: the next one is sent too.
    [Test]
    public void NpcAttackThatShakes_IsSentAgain() {
        SkillMetadata skill = Breaking(50100748, 80);
        StartCaster(Rig, Keys, skill);
        PlaceObjects(Object("pillar", npc.Position, new Vector3(150, 150, 300)));
        long start = Field.FieldTick;
        Assert.Multiple(() => {
            Assert.That(AttackAt(skill, start), Is.EqualTo(1));
            Assert.That(AttackAt(skill, start + 1), Is.EqualTo(1));
        });
    }

    // An attack's check allocates nothing when the map has no objects, when the range has no shape and when its
    // area meets none of the map's objects (the shapes are made once per map).
    [Test]
    public void NpcAttack_CheckAllocatesNothingWhenItMeetsNoObject() {
        SkillMetadata skill = Breaking(50100869, 95);
        StartCaster(Rig, Keys, skill);
        SkillRecord cast = CastOf(skill);
        Assert.That(cast.TrySetAttackPoint(0), Is.True);
        Prism area = cast.Attack.GetPrism(npc.Position, npc.Rotation.Z);
        var none = new Prism(IPolygon.Null, 0, 0);

        long Allocated(Action check) {
            check();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++) {
                check();
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        PlaceObjects();
        Assert.That(Allocated(() => Field.VibrateAttack(cast, area)), Is.EqualTo(0), "no objects");
        PlaceObjects(Enumerable.Range(0, 200)
            .Select(i => Object($"far{i}", npc.Position + new Vector3(5000 + 100 * i, 3000, 0), new Vector3(150, 150, 300), rotation: new Vector3(0, 0, i)))
            .ToArray());
        Assert.That(Allocated(() => Field.VibrateAttack(cast, area)), Is.EqualTo(0), "objects the area misses");
        Assert.That(Sent(SendOp.Vibrate, out _), Is.EqualTo(0));
        SkillRecord shapeless = CastOf(Breaking(50100869, 95, BoxRange with { Type = SkillRegion.None }));
        Assert.That(shapeless.TrySetAttackPoint(0), Is.True);
        Assert.That(Allocated(() => Field.VibrateAttack(shapeless, none)), Is.EqualTo(0), "no shape");
    }
}
