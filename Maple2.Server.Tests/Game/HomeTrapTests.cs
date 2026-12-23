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

    // 70000141: one attack on a box 100 wide, 100 deep and 70 high, apply target 7, that gives its own buff.
    private static SkillMetadata Stun() {
        var range = new SkillMetadataRange(SkillRegion.Box, 100, 70, 100, 0, 0, default, default, IncludeCasterType.Exclude,
            ApplyTargetType.Player4, SkillTargetType.None);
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
