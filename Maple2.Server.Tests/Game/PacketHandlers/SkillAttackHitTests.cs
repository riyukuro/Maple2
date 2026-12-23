using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Util;
using Maple2.Tools.VectorMath;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using System.Linq;
using Maple2.Server.Game.PacketHandlers.Field;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A cast's hits as the client sends them (Skill 1 0, the attack point; Skill 1 1, the objects its magic hit; Skill 2,
// the next motion of a cast): a region's hit on an npc it covers pays, one it does not cover or a packet whose facing
// is off pays nothing; an arrow's hit pays inside its step; a point with no target finds a corpse in range; a motion
// point the skill has is taken and one it has not is refused. The ids are made up.
public class SkillAttackHitTests : TriggerTestBase {
    private const int SkillId = 90000961, NpcId = 22000961;
    private const long CastUid = 7, AttackUid = 100;
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private FieldNpc npc = null!;

    // A box 300 long and 200 wide ahead of the caster, hostile targets, one motion or two.
    private static SkillMetadataAttack Attack(SkillMetadataArrow? arrow = null) {
        var range = new SkillMetadataRange(SkillRegion.Box, Distance: 300, Height: 200, Width: 200, EndWidth: 0, RotateZDegree: 0,
            RangeAdd: Vector3.Zero, RangeOffset: Vector3.Zero, IncludeCaster: IncludeCasterType.Exclude, ApplyTarget: ApplyTargetType.Hostile,
            CastTarget: SkillTargetType.Target);
        return (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            Point = "", TargetCount = 5, CompulsionTypes = [], Skills = [], SkillsOnDamage = [], Range = range,
            Arrow = arrow ?? (SkillMetadataArrow) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataArrow)),
            Damage = new SkillMetadataDamage(Count: 1, Rate: 1f, HitSpeed: 1, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false,
                Push: new SkillMetadataPush(Type: 0, EaseType: 0, ApplyField: 0, Distance: 0, UpDistance: 0, Down: 0,
                    Fall: false, Duration: 0, Probability: 0, Priority: 0, PriorityHitImmune: 0)),
        };
    }

    // A field with the flat test navmesh and an npc 100 ahead of the player (facing 0 faces -y), the skill cast.
    private void Cast(SkillMetadataAttack attack, Vector3? npcAt = null, int motions = 1, Vector3 from = default, bool held = false) {
        Start();
        test.EnterMap(TestGameSession.Map(2000001) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) });
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        // An npc's debug markers (MovementState) are these items.
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, QuestConditionWiringTests.NpcTable(QuestConditionWiringTests.Npc(NpcId)));

        SkillMetadata cast = QuestConditionWiringTests.CastSkill(SkillId);
        SkillMetadataMotion motion = cast.Data.Motions[0] with { Attacks = [attack] };
        SkillMetadataMotion[] all = motions == 1 ? [motion] : [motion, motion];
        QuestConditionWiringTests.SetSkills(test, cast with {
            Property = cast.Property with { ContinueSkill = held },
            Data = cast.Data with { Motions = all },
        });
        test.Session.Player.Stats.Values[BasicAttribute.Health].Current = 100;
        typeof(Actor<Player>).GetField("Logger", Any)!.SetValue(test.Session.Player, Serilog.Log.ForContext<Player>());
        // The test's player is built without an object id; the field's first npc takes 1.
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(test.Session.Player, 900);
        test.Session.Player.Position = Vector3.Zero;
        test.Session.Player.Rotation = Vector3.Zero;
        // The client has just told its place, so a cast far from it is stood at the player (SkillHitRules.CastTooFar).
        typeof(FieldPlayer).GetProperty("StateSyncTrackingTick", Any)!.SetValue(test.Session.Player, Field.FieldTick);

        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        npc = Field.SpawnNpc(metadata!, npcAt ?? new Vector3(0, -100, 0), Vector3.Zero)!;

        Handle(writer => {
            writer.WriteByte(0);
            writer.WriteLong(CastUid);
            writer.WriteInt((int) Field.FieldTick);
            writer.WriteInt(SkillId);
            writer.WriteShort(1);
            writer.WriteByte(0);
            writer.Write(from);
            writer.Write(-Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.WriteFloat(0);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteLong(0);
            writer.WriteLong(0);
        });
        Assert.That(test.Session.Player.ActiveSkills.Get(CastUid), Is.Not.Null, "the cast runs");
        test.TakeSent();
    }

    // The attack point packet (Skill 1 0): attack 100 at attack point 0, its tag naming targetId.
    private void Point(int targetId) {
        Handle(writer => {
            writer.WriteByte(1);
            writer.WriteByte(0);
            writer.WriteLong(CastUid);
            writer.WriteByte(0);
            writer.Write(Vector3.Zero);
            writer.Write(-Vector3.UnitY);
            writer.WriteByte(1);
            writer.WriteInt(0);
            writer.WriteLong(AttackUid);
            writer.WriteInt(targetId);
            writer.WriteByte(0);
            writer.WriteBool(false);
        });
    }

    // The target packet (Skill 1 1) of attack 100: the impact, the owner's position (the arrow's step end), the facing
    // and the objects hit.
    private void Target(Vector3 impact, Vector3 owner, Vector3 direction, params int[] ids) {
        Handle(writer => {
            writer.WriteByte(1);
            writer.WriteByte(1);
            writer.WriteLong(CastUid);
            writer.WriteLong(AttackUid);
            writer.Write(impact);
            writer.Write(owner);
            writer.Write(direction);
            writer.WriteByte(0);
            writer.WriteByte((byte) ids.Length);
            writer.WriteInt(0);
            foreach (int id in ids) {
                writer.WriteInt(id);
                writer.WriteByte(0);
            }
        });
    }

    private ILogEventSink? sink; // takes the handler's lines
    private int late; // the silence before the packets, in ms

    [TearDown]
    public void Forget() => (sink, late) = (null, 0);

    private void Handle(System.Action<Maple2.PacketLib.Tools.ByteWriter> write) {
        var handler = new SkillHandler { SkillMetadata = Field.SkillMetadata, TableMetadata = null! };
        if (sink != null) {
            for (System.Type? type = typeof(SkillHandler); type != null; type = type.BaseType) {
                type.GetField("Logger", Any | BindingFlags.DeclaredOnly)?.SetValue(handler, new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(sink).CreateLogger());
            }
        }
        Maple2.PacketLib.Tools.ByteReader packet = TestGameSession.Packet(write);
        // As the field hands it to the handler.
        var queued = new FieldPacketReader(packet.Buffer, packet.Length, 0) { ArrivedMs = Field.FieldTick, SinceMs = Field.FieldTick - late };
        handler.Handle(test.Session, new BoundedPacketReader(queued, packet.Length));
    }

    private SkillRecord Record => test.Session.Player.ActiveSkills.Get(CastUid)!;

    [Test]
    public void ARegionsHitOnAnNpcItCovers_Pays() {
        Cast(Attack());
        Point(npc.ObjectId);
        Target(Vector3.Zero, Vector3.Zero, Vector3.Zero, npc.ObjectId);
        Assert.That(Record.Targets.Keys, Is.EquivalentTo(new[] { npc.ObjectId }));
    }

    [Test]
    public void ARegionsHitOnAnNpcOffTheBox_PaysNothing() {
        Cast(Attack(), npcAt: new Vector3(0, 900, 0));
        Point(npc.ObjectId);
        Target(Vector3.Zero, Vector3.Zero, Vector3.Zero, npc.ObjectId);
        Assert.That(Record.Targets, Is.Empty);
    }

    // The packet's facing far from the cast's and the player's: none of its hits pays.
    [Test]
    public void ARegionPacketFacingAway_PaysNothing() {
        Cast(Attack());
        Point(npc.ObjectId);
        Target(Vector3.Zero, Vector3.Zero, new Vector3(0, 0, 180), npc.ObjectId);
        Assert.That(Record.Targets, Is.Empty);
    }

    // An object the field does not have pays nothing; the rest of the packet still pays.
    [Test]
    public void AnUnknownObject_IsSkippedAndTheRestPays() {
        Cast(Attack());
        Point(npc.ObjectId);
        Target(Vector3.Zero, Vector3.Zero, Vector3.Zero, 999999, npc.ObjectId);
        Assert.That(Record.Targets.Keys, Is.EquivalentTo(new[] { npc.ObjectId }));
    }

    // A wall between the caster at the origin and the npc 100 ahead (-y), or one behind the caster.
    private void Wall(bool between, string entity = "") {
        var bounds = between ? new BoundingBox3(new Vector3(-75, -45, -150), new Vector3(75, -30, 150)) : new BoundingBox3(new Vector3(-75, 30, -150), new Vector3(75, 45, 150));
        var wall = new FieldBoxColliderEntity(new FieldEntityId(0, 0, entity), 0.5f * (bounds.Min + bounds.Max with { Z = bounds.Min.Z }), Vector3.Zero, 1f, bounds,
            bounds.Max - bounds.Min, false, false, MapAttribute.grass, 9);
        var map = new FieldAccelerationStructure();
        map.AddEntities(new Dictionary<Vector3S, List<FieldEntity>> { [new Vector3S(0, 0, 0)] = [wall] }, new Vector3S(0, 0, 0), new Vector3S(4, 4, 4), [], 0);
        typeof(FieldManager).GetField("<AccelerationStructure>k__BackingField", Any)!.SetValue(Field, map);
    }

    private static SkillMetadataArrow RayTest(bool on) =>
        (SkillMetadataArrow) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataArrow)) with { RayPhysXTest = on };

    // The client keeps a region hit of an attack with rayPhysxTest only when its line of sight from the owner reaches it
    // (magicdata.cpp:1781-1799): it never sends a hit past a wall, so one that comes pays nothing. Before, it was only
    // logged and paid.
    [Test]
    public void ARegionsHitPastAWall_PaysNothing() {
        Cast(Attack(RayTest(true)));
        Wall(between: true);
        Point(npc.ObjectId);
        var lines = new Lines();
        sink = lines;
        Target(Vector3.Zero, Vector3.Zero, Vector3.Zero, npc.ObjectId);
        Assert.That(Record.Targets, Is.Empty);
        LogEvent line = lines.Events.Single(line => line.MessageTemplate.Text.StartsWith("Region hit past"));
        Assert.That(line.Properties.Keys, Is.EquivalentTo(new[] { "Hits", "SkillId", "Level", "CharacterId", "MapId", "Distance", "Owner", "Target", "Kind", "Box" }), "no name");
    }

    // A wall behind the caster, or an attack without the ray test, leaves the hit paying.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ARegionsHitInSightOrWithoutTheRayTest_Pays(bool between, bool rayTest) {
        Cast(Attack(RayTest(rayTest)));
        Wall(between);
        Point(npc.ObjectId);
        Target(Vector3.Zero, Vector3.Zero, Vector3.Zero, npc.ObjectId);
        Assert.That(Record.Targets.Keys, Is.EquivalentTo(new[] { npc.ObjectId }));
    }

    // A region's hit on another player is checked against that player's hit box, the ride's while he rides
    // (SkillUtils.HitShape): the friendly box's grown area (500 wide) ends 250 to the side, a player standing 310 to
    // the side reaches it only on the wide ride (160 wide, from 230; his 70 by 70 box starts at 275).
    [TestCase(false)]
    [TestCase(true)]
    public void ARegionsHitOnAPlayerPastTheArea_PaysOnlyOnAWideRide(bool mounted) {
        SkillMetadataAttack attack = Attack();
        Cast(attack with { Range = attack.Range with { ApplyTarget = ApplyTargetType.Friendly } });
        TestGameSession other = SecondPlayer();
        FieldPlayer player = other.Session.Player;
        player.Position = new Vector3(310, -150, 0);
        player.Rotation = Vector3.Zero;
        player.Stats.Values[BasicAttribute.Health].Current = 100;
        if (mounted) {
            RideHitBoxTests.Mount(other, RideHitBoxTests.Ride(RideHitBoxTests.Wide), player.ObjectId);
        }

        Point(player.ObjectId);
        Target(Vector3.Zero, Vector3.Zero, Vector3.Zero, player.ObjectId);
        Assert.That(Record.Targets.Keys, Is.EquivalentTo(mounted ? new[] { player.ObjectId } : new int[0]));
    }

    // An arrow's hit on its step from the cast to the npc pays.
    [Test]
    public void AnArrowsHitOnItsStep_Pays() {
        var arrow = (SkillMetadataArrow) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataArrow)) with {
            Collision = new Vector3(50, 50, 50),
        };
        SkillMetadataAttack attack = Attack(arrow) with { MagicPathId = 7 };
        Cast(attack);
        var path = (MagicPath) RuntimeHelpers.GetUninitializedObject(typeof(MagicPath)) with { LifeTime = 1, Velocity = 500, Distance = 300 };
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [7] = [path] }));
        Point(npc.ObjectId);
        Target(new Vector3(0, -90, 0), new Vector3(0, -90, 0), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets.Keys, Is.EquivalentTo(new[] { npc.ObjectId }));
    }

    // A cast of an arrow with the ray test on a path that may be curved, its attack point sent. The npc stands 400 ahead,
    // out of the area's margin from where a wall 30 ahead stops the arrow.
    private void Shoot(bool curved = false) {
        Cast(Attack(RayTest(true) with { Collision = new Vector3(50, 50, 50), BounceType = BounceType.Pierce, BounceCount = 3 }) with { MagicPathId = 7, AttackMethodType = 1 }, npcAt: new Vector3(0, -400, 0));
        var path = (MagicPath) RuntimeHelpers.GetUninitializedObject(typeof(MagicPath)) with {
            LifeTime = 1, Velocity = 3000, Distance = 400, ControlValue0 = curved ? Vector3.UnitX : Vector3.Zero,
        };
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [7] = [path] }));
        Point(npc.ObjectId);
    }

    // An arrow of 500 a second that pierces, at an npc 2500 ahead.
    private void ShootFar(MagicPath? change = null) {
        Cast(Attack(RayTest(false) with { Collision = new Vector3(50, 50, 50), BounceType = BounceType.Pierce, BounceCount = 3 }) with { MagicPathId = 7, AttackMethodType = 1 }, npcAt: new Vector3(0, -2500, 0));
        MagicPath path = change ?? FarPath;
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [7] = [path] }));
    }

    private static MagicPath FarPath =>
        (MagicPath) RuntimeHelpers.GetUninitializedObject(typeof(MagicPath)) with { LifeTime = 6, Velocity = 500, Distance = 3000 };

    // The first packet's own last point was believed: an arrow just fired hit anything its path reaches.
    [Test]
    public void AnArrowJustFired_IsNotYetAtAFarNpc() {
        ShootFar();
        Point(npc.ObjectId);
        Target(new Vector3(0, -2450, 0), new Vector3(0, -2490, 0), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets, Is.Empty);
    }

    // The line stood still for the arrow's whole flight of 4.2 s: its attack point and its hit are handled in one update.
    [TestCase(4500, true)]
    [TestCase(300, false)]
    public void AnArrowOfABurst_CountsFromTheSilenceBeforeIt(int silence, bool pays) {
        ShootFar();
        late = silence;
        Point(npc.ObjectId);
        Target(new Vector3(0, -2450, 0), new Vector3(0, -2490, 0), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.EqualTo(pays));
    }

    // A curve ends where its target is by then, in the time it began with: a target that dashed takes the arrow along.
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void ACurveFollowsATargetThatDashes(bool curved, bool pays) {
        ShootFar(FarPath with { ControlValue0 = curved ? new Vector3(1, 0.5f, 0) : Vector3.Zero });
        Field.Players.TryRemove(npc.ObjectId, out _); // the player, listed by the id it had before the test's own
        npc.Position = new Vector3(0, -300, 0);
        Point(npc.ObjectId);
        npc.Position = new Vector3(0, -2500, 0);
        Target(new Vector3(0, -2450, 0), new Vector3(0, -2490, 0), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.EqualTo(pays));
    }

    // One line for each check that costs hits, refused or only logged: the skill, the map and how far, not whose it is.
    [TestCase(false, true)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(true, false)]
    public void AnArrowChecksLine_NamesTheSkillAndNoPlayer(bool wall, bool refuse) {
        bool before = ArrowCheckSetting.Refuse;
        var lines = new Lines();
        try {
            ArrowCheckSetting.Refuse = refuse;
            if (wall) {
                Shoot();
                Wall(between: true);
            } else {
                ShootFar();
                Point(npc.ObjectId);
            }
            sink = lines;
            float z = wall ? 50 : 0;
            Target(new Vector3(0, wall ? 0 : -2450, z), new Vector3(0, wall ? -390 : -2490, z), -Vector3.UnitY, npc.ObjectId);
        } finally {
            ArrowCheckSetting.Refuse = before;
        }
        Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.EqualTo(!refuse));
        LogEvent line = lines.Events.Single(line => line.MessageTemplate.Text.StartsWith("Arrow check"));
        Assert.That(line.Properties.Keys, Is.EquivalentTo(new[] { "Check", "Action", "Hits", "SkillId", "Level", "CharacterId", "MapId", "Distance", "Last", "Current" }));
        Assert.That(line.RenderMessage(), Does.StartWith($"Arrow check {(wall ? "Wall" : "Step")} ({(refuse ? "refused" : "logged only")}): 1 hits since the last line, skill {SkillId} level 1 of character {test.Session.CharacterId} on map {Field.MapId}, "));
        Assert.That(lines.Events.Count(line => line.MessageTemplate.Text.StartsWith("Target packet hits skipped")), Is.EqualTo(0), "counted once");
    }

    private sealed class Lines : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent line) => Events.Add(line);
    }

    // The client's arrow ends at a wall (magicdata.cpp:1011-1019): a step through one ends there and does not reach the npc.
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void AnArrowsHitPastAWall_PaysNothing(bool between, bool pays) {
        Shoot();
        Wall(between);
        Target(new Vector3(0, 0, 50), new Vector3(0, -390, 50), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.EqualTo(pays));
    }

    // Once a wall stopped the arrow, a step that starts behind that wall hits nothing; it does when the wall is gone.
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void AStoppedArrowsHitFromBehindTheWall_PaysNothing(bool stands, bool pays) {
        Shoot();
        Wall(between: true);
        Target(new Vector3(0, 0, 50), new Vector3(0, -390, 50), -Vector3.UnitY);
        Wall(between: stands);
        Target(new Vector3(0, -380, 50), new Vector3(0, -390, 50), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.EqualTo(pays));
    }

    // Only logged with MS2_ARROW_CHECKS=log, and on a curved path, whose ray does not run along the step.
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void AnArrowsHitPastAWall_PaysWithTheCheckOnLogOrOnACurve(bool log, bool curved) {
        bool before = ArrowCheckSetting.Refuse;
        try {
            ArrowCheckSetting.Refuse = !log;
            Shoot(curved);
            Wall(between: true);
            Target(new Vector3(0, 0, 50), new Vector3(0, -390, 50), -Vector3.UnitY, npc.ObjectId);
            Assert.That(Record.Targets.Keys, Is.EquivalentTo(new[] { npc.ObjectId }));
        } finally {
            ArrowCheckSetting.Refuse = before;
        }
    }

    // A wall that is a trigger mesh stands only while the map's triggers show it, and for a client on a slow line not at
    // once: hidden or just shown, a hit past it pays, an arrow's and a region's. A hit that comes in a burst after a silence
    // may have been made before the wall was shown.
    [TestCase(false, 60_000, 0, true)]
    [TestCase(true, 100, 0, true)]
    [TestCase(true, 60_000, 0, false)]
    [TestCase(true, 5000, 4000, true)]
    [TestCase(true, 5000, 0, false)]
    public void ATriggerMesh_IsAWallOnlyWhileShown(bool shown, int ms, int silence, bool pays) {
        const string entity = "0123456789abcdef0123456789abcdef";
        foreach (bool arrow in new[] { true, false }) {
            if (arrow) {
                Shoot();
            } else {
                Cast(Attack(RayTest(true)));
                Point(npc.ObjectId);
            }
            SetTriggers(new Dictionary<string, int> { [entity] = 3000 }, new Ms2TriggerMesh(1, 3000, shown, false));
            Field.TriggerObjects.Meshes[3000].ShownTick = Field.FieldTick - ms;
            Wall(between: true, entity);
            late = silence;
            Target(arrow ? new Vector3(0, 0, 50) : Vector3.Zero, arrow ? new Vector3(0, -390, 50) : Vector3.Zero, arrow ? -Vector3.UnitY : Vector3.Zero, npc.ObjectId);
            Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.EqualTo(pays), arrow ? "arrow" : "region");
            late = 0;
        }
    }

    // A door or a chest players use, and a thing they carry off, may have no shape at the client any more: never a wall.
    [TestCase("fieldInteracts")]
    [TestCase("fieldLiftables")]
    public void AnObjectPlayersUse_IsNoWall(string list) {
        const string entity = "0123456789abcdef0123456789abcdef";
        Shoot();
        Wall(between: true, entity);
        FieldInfo field = typeof(FieldManager).GetField(list, Any)!;
        ((System.Collections.IDictionary) field.GetValue(Field)!)[entity] = RuntimeHelpers.GetUninitializedObject(field.FieldType.GetGenericArguments()[1]);
        Target(new Vector3(0, 0, 50), new Vector3(0, -390, 50), -Vector3.UnitY, npc.ObjectId);
        Assert.That(Record.Targets.ContainsKey(npc.ObjectId), Is.True);
    }

    // A player's attack point goes to the other players as SkillDamage 0 with the from-server flag off: the original
    // server sends 0 for another player's cast (1 for an npc's), and with 1 the client builds the hit's magic models
    // even with no cast of that uid and starts them on the server clock (CSceneStateGame::FUN_14171c1d0).
    [Test]
    public void APlayersAttackPoint_GoesToOthersNotFromTheServer() {
        Cast(Attack());
        TestGameSession watcher = SecondPlayer();
        watcher.TakeSent();

        Point(npc.ObjectId);

        List<byte[]> sent = watcher.TakeSent().FindAll(packet => TestGameSession.Op(packet) == SendOp.SkillDamage && packet[2] == 0);
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(System.BitConverter.ToInt32(sent[0], 11), Is.EqualTo(test.Session.Player.ObjectId));
        Assert.That(sent[0][41], Is.Zero, "from server");
    }

    // Skill 2: the cast's next motion point, which the skill has, is taken; one past its motions is refused with the
    // use-failed packet.
    [TestCase((byte) 1, (byte) 1, false)]
    [TestCase((byte) 2, (byte) 0, true)]
    public void ASyncsMotionPoint_IsTakenWhenTheSkillHasIt(byte motionPoint, byte after, bool failed) {
        Cast(Attack(), motions: 2);
        Handle(writer => {
            writer.WriteByte(2);
            writer.WriteLong(CastUid);
            writer.WriteInt(SkillId);
            writer.WriteShort(1);
            writer.WriteByte(motionPoint);
            writer.Write(Vector3.Zero);
            writer.Write(-Vector3.UnitY);
            writer.Write(Vector3.Zero);
            writer.Write(Vector3.Zero);
            writer.WriteBool(false);
            writer.WriteBool(false);
            writer.WriteInt(0);
        });
        Assert.Multiple(() => {
            Assert.That(Record.MotionPoint, Is.EqualTo(after));
            Assert.That(test.TakeSent().Count > 0, Is.EqualTo(failed), "the use-failed packet");
        });
    }

    // A held skill's later point stands where the player is by then. A cast sent from 3000 off is stood at the player, and
    // its later point must not stand 3000 past them: the corpse search and a magicControl's guide start at the cast.
    [TestCase(3000)]
    [TestCase(100)]
    public void AHeldSkillsPointAtThePlayer_StandsThere(float off) {
        Cast(Attack(), from: new Vector3(-off, 0, 0), held: true);
        Record.Hits.CountLoop();
        Point(npc.ObjectId);
        Assert.That(Record.Position, Is.EqualTo(Vector3.Zero));
    }

    // A point with no target (the npc died since the client's last search) finds the corpse in the attack's range and
    // hits it; a living npc there is left to the client's own target packet.
    [TestCase(true)]
    [TestCase(false)]
    public void APointWithNoTarget_HitsACorpseInRange(bool corpse) {
        Cast(Attack());
        if (corpse) {
            typeof(FieldNpc).GetProperty("IsCorpse", Any)!.SetValue(npc, true);
        }
        Point(0);
        Assert.That(test.TakeSentOps(), corpse ? Does.Contain(SendOp.SkillDamage) : Does.Not.Contain(SendOp.SkillDamage));
    }
}
