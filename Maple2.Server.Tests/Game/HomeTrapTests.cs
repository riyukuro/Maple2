using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// The trap cubes and the npc cubes of a home (HomeTraps): the skill of a trap takes who stands on it, a turret or a
// dummy is on the field as long as its cube is on the plot.
public class HomeTrapTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
    private const int TrapSkill = 70000141;
    private const int DummyNpc = 52000005;
    private const int TurretNpc = 52000003;
    private const long TrapUid = 7001;
    private const long NpcUid = 7002;
    // A cell far from the entry's (the plot's corner cell, x and y -24).
    private static readonly Vector3B Cell = new(-3, -4, 1);

    private TestGameSession test = null!;
    private HomeFieldManager field = null!;
    private Plot plot = null!;
    private FieldPlayer Player => test.Session.Player;

    private static BeginCondition Always => new(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
        new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);

    // 70000141: one attack on a box 100 wide, 100 deep and 70 high, apply target 7, that leaves out who jumps and gives
    // its own buff.
    private static SkillMetadata Stun() {
        var range = new SkillMetadataRange(SkillRegion.Box, 100, 70, 100, 0, 0, default, default, IncludeCasterType.Exclude,
            ApplyTargetType.Player4, SkillTargetType.None, StateHitIgnore: ActorState.Jump);
        var arrow = new SkillMetadataArrow(Overlap: false, Explosion: false, RayPhysXTest: false, NonTarget: SkillTargetType.None,
            BounceType: BounceType.None, BounceCount: 0, BounceRadius: 0, BounceOverlap: false,
            Collision: default, CollisionAdd: default, RayType: 0);
        var damage = new SkillMetadataDamage(0, 0, 1, 0, false, 0, 0, false, null);
        var buff = new SkillEffectMetadata(1, [new SkillEffectMetadata.Skill(TrapSkill, 1)],
            new SkillEffectMetadataCondition(Always, SkillTargetType.Owner, SkillTargetType.Target, 1, false), null);
        var attack = new SkillMetadataAttack("p0", 0, 5, 0, 0, 0, 0, [], null, range, arrow, damage, [buff], []);
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, true), [attack], new Dictionary<string, byte> { ["p0"] = 0 });
        var level = (SkillMetadataLevel) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [motion],
        };
        return new SkillMetadata(TrapSkill, 1, "Stun trap",
            (SkillMetadataProperty) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)),
            (SkillMetadataState) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataState)), level);
    }

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        test.SetTable(new CubeTrapTable(new Dictionary<int, CubeTrapTable.Entry> {
            [50300004] = new(TrapSkill, 1, 0),
            [50300014] = new(0, 0, DummyNpc),
            [50300007] = new(0, 0, TurretNpc),
        }));
        test.SetServerTable(test.Session.ServerTableMetadata.ConstantsTable with { GlobalCubeSkillIntervalTime = TimeSpan.FromMilliseconds(100) });
        // An npc's movement asks for its debug marker items.
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.Session.Housing.InitNewHome("home", null);
        plot = test.EnterHome();
        field = (HomeFieldManager) test.Session.Field!;
        field.Home.SetArea(25);
        typeof(HomeFieldManager).GetField("pvpMutex", Any)!.SetValue(field, new object());

        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        AdditionalEffectMetadata effect = BuffAttributeTests.Effect(TrapSkill, DisabledBuffTests.Property with { DurationTick = 2000 });
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        FieldInfo skillCache = typeof(MetadataStorage<(int, short), SkillMetadata>).GetField("Cache", Any)!;
        object skillRows = skillCache.GetValue(skills)!;
        skillRows.GetType().GetMethod("AddReplace")!.Invoke(skillRows, [(TrapSkill, (short) 1), Stun()]);

        Set("<SkillMetadata>k__BackingField", skills);
        Set(nameof(FieldManager.FieldActor), new FieldActor(field, 99, field.Metadata, null!));
        Set("<Mobs>k__BackingField", new ConcurrentDictionary<int, FieldNpc>());
        Set("<Pets>k__BackingField", new ConcurrentDictionary<int, FieldPet>());
        Set("<StringIdDeaths>k__BackingField", new NpcStringIdDeaths());
        Set(nameof(FieldManager.Widgets), new Dictionary<string, Maple2.Server.Game.Model.Widget.Widget>());
        Set(nameof(FieldManager.NpcEffects), Activator.CreateInstance(typeof(FieldManager).GetField(nameof(FieldManager.NpcEffects), Any)!.FieldType)!);
        Set("fieldBreakables", new ConcurrentDictionary<string, FieldBreakable>());
        Set("<Navigation>k__BackingField", HomeMaidWalkTests.Home25x25Navigation());
        Set("<NpcMetadata>k__BackingField", AiStateTests.NpcTable(["Idle_A"], Npc(DummyNpc), Npc(TurretNpc)));
        Set("<AiMetadata>k__BackingField", AiStateTests.AiTable(new AiMetadata(string.Empty, [], [], [], [])));
        Set("<FieldTick>k__BackingField", 1_000_000L);

        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(Player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(Player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(Player, new RegenClock());
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() => field.FieldActor.Dispose();

    private void Set(string name, object value) => typeof(FieldManager).GetField(name, Any)!.SetValue(field, value);

    // As the turrets and the dummies are: they cannot walk.
    private static NpcMetadata Npc(int id) {
        NpcMetadata npc = AiStateTests.Npc(id);
        return npc with { AiPath = string.Empty, Action = npc.Action with { WalkSpeed = 0, RunSpeed = 0 } };
    }

    private PlotCube Place(Vector3B cell, long uid, int skill = 0, int npc = 0, float rotation = 0, int itemId = 50300004) {
        // Object ids: the trap, the dummy, the turret.
        int objectId = skill != 0 ? 50300004 : npc == DummyNpc ? 50300014 : 50300007;
        var control = skill != 0 ? InteractCubeControlType.Skill : InteractCubeControlType.InstallNPC;
        var function = new FunctionCubeMetadata(objectId, 0, ConfigurableCubeType.None, InteractCubeState.Available, control, [], 0, null);
        var cube = new PlotCube(TestGameSession.Metadata(itemId), uid) {
            Position = cell,
            Rotation = rotation,
            Type = PlotCube.CubeType.Default,
            Interact = new InteractCube(cell, function),
        };
        plot.Cubes[cell] = cube;
        plot.MarkCubesChanged();
        return cube;
    }

    private void Tick(int count = 1) {
        for (int i = 0; i < count; i++) {
            Set("<FieldTick>k__BackingField", field.FieldTick + 100);
            field.Traps.Update(field.FieldTick);
        }
    }

    private List<FieldNpc> Installed => field.Npcs.Values.Concat(field.Mobs.Values).ToList();
    private int Held => Player.Buffs.EnumerateBuffs(TrapSkill).Count();

    [Test]
    public void AnNpcCube_HasItsNpcOnce_AndTakesItAway() {
        Place(Cell, NpcUid, npc: DummyNpc, rotation: 90);
        Tick();
        FieldNpc npc = Installed.Single();
        Assert.Multiple(() => {
            Assert.That(npc.Value.Id, Is.EqualTo(DummyNpc));
            Assert.That(npc.Position, Is.EqualTo((Vector3) Cell));
            Assert.That(npc.Rotation.Z, Is.EqualTo(90f).Within(0.01f));
            Assert.That(npc.CubeUid, Is.EqualTo(NpcUid));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.FieldAddNpc));
        });

        // The plot changes elsewhere: the npc is the same one, not a second.
        Place(new Vector3B(-10, -10, 1), 7100, skill: TrapSkill);
        Tick(3);
        Assert.That(Installed.Single(), Is.SameAs(npc));

        plot.Cubes.Remove(Cell, out _);
        plot.MarkCubesChanged();
        Tick();
        Assert.That(Installed, Is.Empty);
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.FieldRemoveNpc));
    }

    [Test]
    public void ACubePutInItsPlace_BringsItsOwnNpc() {
        Place(Cell, NpcUid, npc: DummyNpc);
        Tick();
        Place(Cell, NpcUid + 1, npc: TurretNpc);
        Tick();
        Assert.That(Installed.Single().Value.Id, Is.EqualTo(TurretNpc));
        Assert.That(Installed.Single().CubeUid, Is.EqualTo(NpcUid + 1));
    }

    [Test]
    public void ATurnedCube_TurnsItsNpc() {
        PlotCube cube = Place(Cell, NpcUid, npc: TurretNpc);
        Tick();
        FieldNpc npc = Installed.Single();
        cube.Rotate(clockwise: false);
        Tick();
        Assert.That(Installed.Single(), Is.SameAs(npc));
        Assert.That(npc.Rotation.Z, Is.EqualTo(90f).Within(0.01f));
    }

    // The packet names the placed cube and its own position, as GMS2 sends a home's traps.
    [Test]
    public void ATrap_TakesWhoStandsOnIt() {
        Place(Cell, TrapUid, skill: TrapSkill);
        Player.Position = (Vector3) Cell + new Vector3(200, 0, 0);
        Tick(10);
        Assert.That(Held, Is.Zero, "beside it");
        test.TakeSent();

        Player.Position = Cell;
        Tick(10);
        Assert.That(Held, Is.EqualTo(1), "on it");
        byte[] tile = test.TakeSent().First(packet => BitConverter.ToUInt16(packet, 0) == (ushort) SendOp.SkillDamage);
        Assert.Multiple(() => {
            Assert.That(tile[2], Is.EqualTo(6));
            Assert.That(BitConverter.ToInt64(tile, 3), Is.EqualTo(TrapUid));
            Assert.That(BitConverter.ToInt32(tile, 11), Is.EqualTo(TrapSkill));
        });
    }

    // The stun, freeze and dark traps have stateHitIgnore 6: a jump over one is not hit (the field's own search leaves
    // out such a player too).
    [Test]
    public void ATrap_LeavesWhoJumpsOverIt() {
        Place(Cell, TrapUid, skill: TrapSkill);
        Player.Position = Cell;
        Player.State = ActorState.Jump;
        Tick(10);
        Assert.That(Held, Is.Zero, "in a jump");
        Player.State = ActorState.Idle;
        Tick();
        Assert.That(Held, Is.EqualTo(1), "landed on it");
    }

    // A save puts new objects for the same placed cubes on the plot: the npc stays the same one and follows the new cube.
    [Test]
    public void ASavedPlot_KeepsTheNpc() {
        Place(Cell, NpcUid, npc: TurretNpc);
        Place(new Vector3B(-10, -10, 1), TrapUid, skill: TrapSkill);
        Tick();
        FieldNpc npc = Installed.Single();
        test.TakeSent();

        PlotCube saved = Place(Cell, NpcUid, npc: TurretNpc);
        Tick();
        Assert.That(Installed.Single(), Is.SameAs(npc));
        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.FieldRemoveNpc).And.Not.Contain(SendOp.FieldAddNpc));
        saved.Rotate(clockwise: false);
        Tick();
        Assert.That(npc.Rotation.Z, Is.EqualTo(90f).Within(0.01f));
    }

    // A trap whose skill throws and an npc cube that cannot be filled: the other cubes do what they do.
    [Test]
    public void ACubeThatFails_StopsNoOther() {
        const int Broken = 70009999;
        // Wide enough to reach the player on the trap beside it, with an attack that throws once it hits.
        SkillMetadataMotion motion = Stun().Data.Motions[0];
        SkillMetadataAttack attack = motion.Attacks[0];
        attack = attack with { Skills = null!, Range = attack.Range with { Width = 400, Distance = 400 } };
        SkillMetadata broken = Stun() with { Id = Broken, Data = Stun().Data with { Motions = [motion with { Attacks = [attack] }] } };
        object rows = typeof(MetadataStorage<(int, short), SkillMetadata>).GetField("Cache", Any)!.GetValue(field.SkillMetadata)!;
        rows.GetType().GetMethod("AddReplace")!.Invoke(rows, [(Broken, (short) 1), broken]);
        Set("<NpcMetadata>k__BackingField", AiStateTests.NpcTable(["Idle_A"], Npc(DummyNpc), Npc(TurretNpc) with { Property = null! }));
        test.SetTable(new CubeTrapTable(new Dictionary<int, CubeTrapTable.Entry> {
            [50300004] = new(Broken, 1, 0),
            [50300007] = new(0, 0, TurretNpc),
            [50300014] = new(0, 0, DummyNpc),
            [50300005] = new(TrapSkill, 1, 0),
        }));
        Place(Cell, TrapUid, skill: Broken);
        Place(new Vector3B(-5, -4, 1), NpcUid, npc: TurretNpc);
        Place(new Vector3B(-6, -4, 1), NpcUid + 1, npc: DummyNpc);
        PlotCube good = Place(new Vector3B(-4, -4, 1), TrapUid + 1, skill: TrapSkill);
        good.Interact = new InteractCube(good.Position, new FunctionCubeMetadata(50300005, 0, ConfigurableCubeType.None, InteractCubeState.Available,
            InteractCubeControlType.Skill, [], 0, null));
        Player.Position = good.Position;
        Assert.DoesNotThrow(() => Tick(10));
        Assert.That(Installed.Select(npc => npc.Value.Id), Is.EqualTo(new[] { DummyNpc }));
        Assert.That(Held, Is.EqualTo(1));
    }

    // Nobody is held by the traps between two ticks, so a player who left is not kept by an empty home.
    [Test]
    public void NoPlayerIsKeptPastTheTick() {
        Place(Cell, TrapUid, skill: TrapSkill);
        Player.Position = Cell;
        Tick();
        var kept = (System.Collections.IList) typeof(HomeTraps).GetField("reached", Any)!.GetValue(field.Traps)!;
        Assert.That(kept, Is.Empty);
    }

    [Test]
    public void ATrapTakenAway_TakesNobody() {
        Place(Cell, TrapUid, skill: TrapSkill);
        Tick();
        plot.Cubes.Remove(Cell, out _);
        plot.MarkCubesChanged();
        Player.Position = Cell;
        Tick(10);
        Assert.That(Held, Is.Zero);
    }

    // The way in and the builder are spared: a trap on the entry's cell, one beside an entry cube, one a player with a
    // cube in hand stands on.
    [Test]
    public void ATrap_SparesTheEntryAndTheBuilder() {
        Vector3 entry = field.Home.CalculateSafePosition([]);
        Vector3B entryCell = entry;
        Place(entryCell, TrapUid, skill: TrapSkill);
        Player.Position = entryCell;
        Tick(10);
        Assert.That(Held, Is.Zero, "the entry's cell");

        Place(Cell, TrapUid + 1, skill: TrapSkill);
        plot.Cubes[new Vector3B(Cell.X + 1, Cell.Y, Cell.Z)] = new PlotCube(TestGameSession.Metadata(Constant.PortalEntryId), 7200) {
            Position = new Vector3B(Cell.X + 1, Cell.Y, Cell.Z),
            Type = PlotCube.CubeType.Default,
        };
        plot.MarkCubesChanged();
        Player.Position = Cell;
        Tick(10);
        Assert.That(Held, Is.Zero, "beside an entry cube");

        var other = new Vector3B(-10, -10, 1);
        PlotCube held = Place(other, TrapUid + 2, skill: TrapSkill);
        Player.Position = other;
        test.Session.HeldCube = held;
        Tick(10);
        Assert.That(Held, Is.Zero, "a cube in hand");
        test.Session.HeldCube = null;
        Tick(10);
        Assert.That(Held, Is.EqualTo(1), "the hand empty");
    }

    // A burn of 5% of the health a tick, from a trap: it takes none outside the home's match. Another caster's does.
    [Test]
    public void ATrapsBurn_TakesNoHealthOutsideAMatch() {
        Assert.That(field.Traps.Hurts(field.FieldActor, Player), Is.False);
        Assert.That(field.Traps.Hurts(Player, Player), Is.True);

        Place(Cell, NpcUid, npc: TurretNpc);
        Tick();
        Assert.That(field.Traps.Hurts(Installed.Single(), Player), Is.False);

        // The tick itself: the field's (a trap's) and the turret's leave the health, another caster's takes it.
        Assert.That(LostTo(field.FieldActor), Is.Zero);
        Assert.That(LostTo(Installed.Single()), Is.Zero);
        Assert.That(LostTo(Player), Is.EqualTo(50));
    }

    // The burn stays on a player who leaves the home: it takes nothing there either. A burn from another map's field is
    // no trap's: it takes its health inside a home too.
    [Test]
    public void ATrapsBurn_IsTheSameOutsideTheHome() {
        FieldActor trap = field.FieldActor;
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager elsewhere = test.Session.Field!;
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(elsewhere, 1_000_000L);
        using var otherField = new FieldActor(elsewhere, 98, elsewhere.Metadata, null!);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, elsewhere);
        Assert.That(LostTo(trap), Is.Zero, "a trap's burn, away from the home");

        test.Session.Field = field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, field);
        Assert.That(LostTo(otherField), Is.EqualTo(50), "another map's burn, in the home");
    }

    private long LostTo(IActor caster) {
        AdditionalEffectMetadata burn = DisabledBuffTests.Effect(1) with {
            Dot = new AdditionalEffectMetadataDot(new AdditionalEffectMetadataDot.DotDamage(AttackType.None, Element.None, UseGrade: false,
                Rate: 0, HpValue: 50, SpValue: 0, EpValue: 0, DamageByTargetMaxHp: 0, RecoverHpByDamage: 0, IsConstDamage: true, NotKill: false), null),
        };
        Buff tick = DisabledBuffTests.Held(burn, true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(tick, caster);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(tick, Player);
        Stat health = Player.Stats.Values[BasicAttribute.Health];
        health.AddTotal(1000 - health.Total);
        health.Current = 1000;
        typeof(Buff).GetMethod("ApplyDotDamage", Any)!.Invoke(tick, null);
        return 1000 - health.Current;
    }

    // A turret or a dummy is no mob: it is never killed, pushed or walked from its cube.
    [Test]
    public void ACubesNpc_StaysOnItsCube() {
        Place(Cell, NpcUid, npc: DummyNpc, rotation: 90);
        Tick();
        FieldNpc npc = Installed.Single();
        Assert.That(npc.FixedOnCube, Is.True);
        // A hit of far more than its health.
        var skill = new SkillMetadata(1, 1, null, (SkillMetadataProperty) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)), null!, null!);
        long hit = npc.Stats.Values[BasicAttribute.Health].Total * 10 + 5000;
        var attack = (SkillMetadataAttack) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: hit,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        npc.ApplyDamage(Player, new DamageRecord(skill, attack), attack);
        Assert.That(npc.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(1));
        for (int i = 0; i < 30; i++) {
            Set("<FieldTick>k__BackingField", field.FieldTick + 100);
            npc.Update(field.FieldTick);
        }
        Assert.Multiple(() => {
            Assert.That(npc.IsDead, Is.False);
            Assert.That(npc.Position, Is.EqualTo((Vector3) Cell));
            Assert.That(npc.Rotation.Z, Is.EqualTo(90f).Within(0.01f));
        });
    }

    // 200 traps side by side and 20 players walking over them: the time and the memory of a tick, and what goes out.
    [Test]
    public void AFullPlot_With20Players_IsCheap() {
        long uid = 8000;
        for (sbyte x = -20; x < 0; x++) {
            for (sbyte y = -20; y < -10; y++) {
                Place(new Vector3B(x, y, (sbyte) 1), uid++, skill: TrapSkill);
            }
        }
        // Copies of the player with a place of their own; they share its session and buffs.
        MethodInfo clone = typeof(object).GetMethod("MemberwiseClone", Any)!;
        for (int i = 0; i < 20; i++) {
            var copy = (FieldPlayer) clone.Invoke(Player, null)!;
            typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(copy, 500_000 + i);
            typeof(Actor<Player>).GetField("<Transform>k__BackingField", Any)!.SetValue(copy, new Maple2.Tools.VectorMath.Transform {
                Position = (Vector3) new Vector3B(-20 + i, -20 + i % 10, 1),
            });
            field.Players[copy.ObjectId] = copy;
        }
        Tick(5);
        test.TakeSent();

        const int Ticks = 200;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Tick(Ticks);
        double micros = clock.Elapsed.TotalMicroseconds / Ticks;
        long bytes = (GC.GetAllocatedBytesForCurrentThread() - before) / Ticks;
        List<byte[]> tiles = test.TakeSent().Where(packet => BitConverter.ToUInt16(packet, 0) == (ushort) SendOp.SkillDamage).ToList();
        TestContext.Out.WriteLine($"200 traps, 20 players on them: {micros:F0} us and {bytes} bytes a tick, {tiles.Count / (double) Ticks:F1} trap packets of {(tiles.Count == 0 ? 0 : tiles[0].Length)} bytes");
        Assert.That(tiles, Is.Not.Empty);
        // One packet for each player on a trap, to everyone here (the player and the 20 copies), never one for each trap near.
        Assert.That(tiles.Count / Ticks, Is.EqualTo(20 * 21));
        // Every trap near searched, this was 977 KB a tick; the packets to 21 players are most of what is left.
        // Measured on an optimized build; a Debug build allocates about half as much again.
#if !DEBUG
        Assert.That(bytes, Is.LessThan(500_000));
#endif
    }

    // A full plot with nobody near: no trap searches or sends.
    [Test]
    public void AFullPlot_WithNobodyNear_SendsNothing() {
        long uid = 8000;
        for (sbyte x = -20; x < 0; x++) {
            for (sbyte y = -20; y < -10; y++) {
                Place(new Vector3B(x, y, (sbyte) 1), uid++, skill: TrapSkill);
            }
        }
        for (sbyte x = -10; x < 0; x++) {
            Place(new Vector3B(x, (sbyte) -1, (sbyte) 1), uid++, npc: DummyNpc);
        }
        Player.Position = new Vector3(3000, 3000, 3000);
        Tick();
        Assert.That(Installed, Has.Count.EqualTo(10));
        test.TakeSent();

        var clock = System.Diagnostics.Stopwatch.StartNew();
        long before = GC.GetAllocatedBytesForCurrentThread();
        const int Ticks = 1000;
        for (int i = 0; i < Ticks; i++) {
            field.Traps.Update(field.FieldTick + i * 50);
        }
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        TestContext.Out.WriteLine($"200 traps and 10 npcs, nobody near: {clock.Elapsed.TotalMicroseconds / Ticks:F2} us and {bytes / Ticks} bytes a tick");
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(bytes / Ticks, Is.LessThan(2000));
    }
}
