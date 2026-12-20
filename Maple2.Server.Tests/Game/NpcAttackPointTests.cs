using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Model.State;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// An npc's attack point (SkillState.SkillCastAttack, which the npc AI's cast task fires at each of the motion's
// attack points): the server finds the targets in the attack's range at the npc, hits them and broadcasts the
// damage, as the client never searches for an npc's cast. A spawned mob at the origin facing +x and the session's
// player.
public class NpcAttackPointTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MobId = 21000001;
    private const int SkillId = 21000011;

    private FieldNpc mob = null!;
    private FieldPlayer Player => test.Session.Player;
    private long Health => Player.Stats.Values[BasicAttribute.Health].Current;

    private static readonly SkillMetadataArrow NoArrow = new(false, false, false, SkillTargetType.None, BounceType.None, 0, 0,
        false, default, default, 0);

    [SetUp]
    public void SpawnMob() {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, Field);
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(Player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(Player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(Player, new RegenClock());
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        // The debug marker items every npc's movement makes.
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            TriggerNpcSpawnTests.NpcTable(TriggerNpcSpawnTests.Npc(MobId, 0)));
        Assert.That(Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata), Is.True);
        mob = Field.SpawnNpc(metadata!, Vector3.Zero, Vector3.Zero)!;
        // The test player's object id is its character's (1), as is the field's first npc's: a field never gives two
        // actors one id, and a swept shot's search leaves out the caster's id.
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(Player, mob.ObjectId + 1000);

        Stat health = Player.Stats.Values[BasicAttribute.Health];
        health.AddTotal(10000 - health.Total);
        health.Add(10000 - health.Current);
    }

    // A cylinder of radius 300 around the npc that takes hostile targets, and a constant hit of 300 (no evasion roll).
    private static SkillMetadataAttack Attack(int targetCount = 1, float distance = 300, ApplyTargetType apply = ApplyTargetType.Hostile) {
        return (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            Point = "Attack_01_A",
            TargetCount = targetCount,
            CompulsionTypes = [],
            Skills = [],
            SkillsOnDamage = [],
            Arrow = NoArrow,
            Range = new SkillMetadataRange(SkillRegion.Cylinder, distance, 150, 0, 0, 0, Vector3.Zero, Vector3.Zero,
                IncludeCasterType.Exclude, apply, SkillTargetType.None),
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 300,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
    }

    private SkillRecord Cast(params SkillMetadataAttack[] attacks) {
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty("Attack_01_A", 1, 0, false), attacks, new Dictionary<string, byte>());
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Motions = [motion] };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var cast = new SkillRecord(new SkillMetadata(SkillId, 1, null, property, null!, level), 501, mob);
        Assert.That(cast.TrySetMotionPoint(0), Is.True);
        return cast;
    }

    // The field's effect table: plain 10 s buffs of one stack with no begin condition.
    private void Effects(params int[] ids) {
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach (int id in ids) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, (short) 1), BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 10000 })]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
    }

    private static readonly BeginCondition Always = new(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
        new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);

    // A conditionSkill row: the effects, given to the actor skillTarget names.
    private static SkillEffectMetadata Condition(SkillTargetType target, bool randomCast = false, params int[] ids) =>
        new(0, ids.Select(id => new SkillEffectMetadata.Skill(id, 1)).ToArray(),
            new SkillEffectMetadataCondition(Always, SkillTargetType.Owner, target, 1, randomCast), null);

    private int DamageSent() => test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.SkillDamage);

    // A player within the range takes the hit, and the field hears the damage.
    [Test]
    public void APlayerInRangeTakesTheHit() {
        Player.Position = new Vector3(200, 0, 0);
        SkillRecord cast = Cast(Attack());
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Health, Is.EqualTo(9700));
        Assert.That(cast.Targets.Keys, Is.EqualTo(new[] { Player.ObjectId }));
        Assert.That(DamageSent(), Is.GreaterThanOrEqualTo(1));
    }

    // A player past the range is not hit, whatever targets the AI passed in: the range search decides.
    [Test]
    public void APlayerOutOfRangeIsNotHit() {
        Player.Position = new Vector3(500, 0, 0);
        SkillRecord cast = Cast(Attack());
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        Assert.That(Health, Is.EqualTo(10000));
        Assert.That(cast.Targets, Is.Empty);
        Assert.That(DamageSent(), Is.Zero);
    }

    // An attack that takes friendly targets does not hit the npc's enemies.
    [Test]
    public void AFriendlyRangeDoesNotTakeThePlayer() {
        Player.Position = new Vector3(100, 0, 0);
        SkillRecord cast = Cast(Attack(apply: ApplyTargetType.Friendly));

        mob.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Health, Is.EqualTo(10000));
    }

    // An attack point the motion does not have does nothing.
    [Test]
    public void AnAttackPointPastTheMotionDoesNothing() {
        Player.Position = new Vector3(100, 0, 0);
        SkillRecord cast = Cast(Attack());
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 1, []);

        Assert.That(Health, Is.EqualTo(10000));
        Assert.That(cast.AttackPoint, Is.Zero);
        Assert.That(DamageSent(), Is.Zero);
    }

    // conditionSkill with dependOnDamageCount (the attack's SkillsOnDamage): each target the hit damaged gets the
    // effect (skillTarget 2), or the npc itself (skillTarget 1, the owner) once the hit landed.
    [TestCase(SkillTargetType.Target, true, false)]
    [TestCase(SkillTargetType.Owner, false, true)]
    public void AnOnDamageEffectFollowsTheHit(SkillTargetType target, bool onPlayer, bool onMob) {
        Effects(70000001);
        Player.Position = new Vector3(200, 0, 0);
        SkillRecord cast = Cast(Attack() with { SkillsOnDamage = [Condition(target, ids: 70000001)] });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Health, Is.EqualTo(9700));
        Assert.That(Player.Buffs.EnumerateBuffs(70000001).Count > 0, Is.EqualTo(onPlayer));
        Assert.That(mob.Buffs.EnumerateBuffs(70000001).Count > 0, Is.EqualTo(onMob));
    }

    // A hit that dealt nothing (an evaded one: True Evasion 1000 evades every rolled hit) gives no on-damage effect.
    [Test]
    public void AnEvadedHitGivesNoOnDamageEffect() {
        Effects(70000001);
        Player.Position = new Vector3(200, 0, 0);
        Player.Stats.Values[SpecialAttribute.TrueEvasion].AddTotal(1000);
        SkillMetadataAttack attack = Attack() with {
            SkillsOnDamage = [Condition(SkillTargetType.Target, ids: 70000001)],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 1, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };

        mob.SkillState.SkillCastAttack(Cast(attack), 0, []);

        Assert.That(Health, Is.EqualTo(10000));
        Assert.That(Player.Buffs.EnumerateBuffs(70000001), Is.Empty);
    }

    // An attack with no hits (damage count 0) gives its on-damage effects to the targets it took all the same.
    [Test]
    public void AnAttackWithoutHitsGivesItsOnDamageEffects() {
        Effects(70000001);
        Player.Position = new Vector3(200, 0, 0);
        SkillMetadataAttack attack = Attack() with {
            SkillsOnDamage = [Condition(SkillTargetType.Target, ids: 70000001)],
            Damage = new SkillMetadataDamage(Count: 0, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };

        mob.SkillState.SkillCastAttack(Cast(attack), 0, []);

        Assert.That(Health, Is.EqualTo(10000));
        Assert.That(Player.Buffs.EnumerateBuffs(70000001), Has.Count.EqualTo(1));
    }

    // randomCast: an effect row that lists several effects gives one of them, picked at random, where a plain row
    // gives them all.
    [Test]
    public void ARandomCastRowGivesOneOfItsEffects() {
        int[] ids = [70000001, 70000002, 70000003];
        Effects(ids);
        for (int i = 0; i < 10; i++) {
            foreach (int id in ids) {
                Player.Buffs.Remove(id, mob.ObjectId);
            }
            mob.ApplyEffect(mob, Player, Condition(SkillTargetType.Target, randomCast: true, ids), Field.FieldTick);
            Assert.That(ids.Count(id => Player.Buffs.EnumerateBuffs(id).Count > 0), Is.EqualTo(1));
        }

        mob.ApplyEffect(mob, Player, Condition(SkillTargetType.Target, randomCast: false, ids), Field.FieldTick);
        Assert.That(ids.Count(id => Player.Buffs.EnumerateBuffs(id).Count > 0), Is.EqualTo(3));
    }

    // Each attack point hits again, with its own target set: the second point's narrower range misses the player the
    // first one hit.
    [Test]
    public void EachAttackPointSearchesAgain() {
        Player.Position = new Vector3(200, 0, 0);
        SkillRecord cast = Cast(Attack(), Attack(distance: 100));

        mob.SkillState.SkillCastAttack(cast, 0, []);
        Assert.That(Health, Is.EqualTo(9700));
        mob.SkillState.SkillCastAttack(cast, 1, []);
        Assert.That(Health, Is.EqualTo(9700));
        Assert.That(cast.Targets, Is.Empty);

        Player.Position = new Vector3(50, 0, 0);
        mob.SkillState.SkillCastAttack(cast, 1, []);
        Assert.That(Health, Is.EqualTo(9400));
    }

    // A straight path along the cast direction (rotate), fired 80 up, with no delay.
    private static MagicPath Path(float distance, float velocity) {
        return new MagicPath(Align: false, AlignHeight: 0, Rotate: true, IgnoreAdjust: false, ExplosionByDestroy: true,
            CatmullRom: false, IgnorePhysXTestInitPosition: false, IgnoreCancelAtSpawnTime: false,
            Direction: new Vector3(0, 1, 0), FireOffset: new Vector3(0, 0, 80), FireFixed: default, ControlValue0: default,
            ControlValue1: default, ControlEndOffsetValue: default, TraceTargetOffset: false, TraceTargetDuration: 0,
            Velocity: velocity, Distance: distance, RotateZDegree: 0, LifeTime: 0, DelayTime: 0, SpawnTime: 0,
            DestroyTime: 0.1f, ControlRate: 0, LookAtType: 0, PiercingAttackInterval: 0, PiercingAttackMaxTargetCount: 0,
            NonTargetMoveDistance: 0, MoveEndHoldDuration: 0);
    }

    // The wave's arrow (KR 49200001): an overlap arrow with a 280 x 50 x 125 box that pierces 50.
    private static readonly SkillMetadataArrow Wave = new(Overlap: true, Explosion: false, RayPhysXTest: false,
        NonTarget: SkillTargetType.Owner, BounceType: BounceType.Pierce, BounceCount: 50, BounceRadius: 0, BounceOverlap: false,
        Collision: new Vector3(280, 50, 125), CollisionAdd: new Vector3(0, -25, 50), RayType: 0);

    // Pyrros Fard's fireball arrow (KR 50100788 level 2, attack point 1): an explosion box of 80 x 10 x 80 with
    // collisionAdd (0, 50, -20), no overlap, nonTarget 0.
    private static readonly SkillMetadataArrow Fireball = new(Overlap: false, Explosion: true, RayPhysXTest: false,
        NonTarget: SkillTargetType.None, BounceType: BounceType.None, BounceCount: 0, BounceRadius: 0, BounceOverlap: false,
        Collision: new Vector3(80, 10, 80), CollisionAdd: new Vector3(0, 50, -20), RayType: 0);

    private const int PathId = 49200001;

    private void Paths(params MagicPath[] paths) =>
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [PathId] = paths }));

    private List<byte[]> TargetPackets(List<byte[]> sent) =>
        sent.Where(packet => TestGameSession.Op(packet) == SendOp.SkillDamage && packet[2] == 0).ToList();

    // A magic path that does not fly: each path sends its target packet, the first one naming the target the AI
    // passed in (the record's target id, the packet's last record) as the arrow needs a target (nonTarget 0), and the
    // cast turns to that target.
    // The hit is still the range at the npc. The player stands on the floor, the npc one under it (NpcGround), so the
    // cast's direction to the player rises 1 in 200.
    [Test]
    public void APathThatDoesNotFlySendsItsTargetAndKeepsTheRangeHit() {
        Paths(Path(0, 0), Path(0, 0));
        Player.Position = new Vector3(0, 200, 0);
        SkillRecord cast = Cast(Attack() with { MagicPathId = PathId, Arrow = Fireball });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        List<byte[]> targets = TargetPackets(test.TakeSent());
        Assert.That(targets, Has.Count.EqualTo(2));
        Assert.That(BitConverter.ToInt32(targets[0], targets[0].Length - 6), Is.EqualTo(Player.ObjectId));
        Vector3 up = Vector3.Normalize(Player.Position - mob.Position);
        Assert.That(mob.Position.Z, Is.EqualTo(-NpcGround.Depth).Within(1e-5));
        Assert.That(cast.Direction.Y, Is.EqualTo(up.Y).Within(1e-6));
        Assert.That(cast.Direction.Z, Is.EqualTo(up.Z).Within(1e-6));
        Assert.That(Health, Is.EqualTo(9700));
    }

    // A hostile record names its target exactly when the arrow needs one (nonTarget 0), with or without overlap, as
    // the client's own casts do (SkillArrow::IsNonTargetOne in StateSkill::PickAttackTargets, stateskill.cpp:2571 and
    // 2642) and as KMS2 and GMS2 packets do for npcs: no record of a nonTarget 1 arrow names a target, and the
    // nonTarget 0 arrows name theirs. Pyrros Fard's fireball (KR 50100788 level 2, the second attack: an explosion
    // arrow without overlap on a path fired 300 up) named none, so the client flew it level along the cast direction
    // over the area it hits instead of down at the target (riyukuro/MS2Godot#231). The wave (overlap, nonTarget 1)
    // named its target and homed in on it, where the client's own casts fly it straight.
    [TestCase(true)]
    [TestCase(false)]
    public void AHostileRecordNamesItsTargetWhenTheArrowNeedsOne(bool needsTarget) {
        Paths(Path(2000, 1400) with { FireOffset = new Vector3(-100, 240, 300) });
        Player.Position = new Vector3(0, 700, 0);
        SkillRecord cast = Cast(Attack(distance: 1400) with { MagicPathId = PathId, Arrow = needsTarget ? Fireball : Wave });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(needsTarget ? Player.ObjectId : 0));
    }

    // The arrow's target is one the attack's range takes (StateSkill::PickAttackTargets names the targets of its range
    // search): the npc's battle target past the range is not named, so the shot flies its path without homing. KMS2 and
    // GMS2 packets of npc casts agree: Schatten's eight shots (KR 49500008 level 2, a range of no size) name none in 12
    // casts, the cannon's (KR 49286001, a box 900 deep) none in 70. The fireball's range is 1,400; the player stands
    // at 700 or 2,000.
    [TestCase(true)]
    [TestCase(false)]
    public void AHostileRecordNamesItsTargetOnlyWhenTheRangeTakesIt(bool inRange) {
        Paths(Path(2000, 1400) with { FireOffset = new Vector3(-100, 240, 300) });
        Player.Position = new Vector3(0, inRange ? 700 : 2000, 0);
        SkillRecord cast = Cast(Attack(distance: 1400) with { MagicPathId = PathId, Arrow = Fireball });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(inRange ? Player.ObjectId : 0));
    }

    // A target count can leave the battle target out of the actors the range search takes though the range holds it:
    // with a count of 1, another player at 300 is taken first and the player at 700 is not. The record still names the
    // battle target, as the range holds it (the area itself is tested, SkillUtils.HitShape).
    [Test]
    public void AHostileRecordNamesItsTargetWhenTheCountLeavesItOut() {
        FieldPlayer nearer = AddPlayer(Player.ObjectId + 1, new Vector3(0, 300, 0));
        Paths(Path(2000, 1400) with { FireOffset = new Vector3(-100, 240, 300) });
        Player.Position = new Vector3(0, 700, 0);
        SkillRecord cast = Cast(Attack(targetCount: 1, distance: 1400) with { MagicPathId = PathId, Arrow = Fireball });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        Assert.That(cast.Targets.Keys, Is.EqualTo(new[] { nearer.ObjectId }), "the count takes the nearer player only");
        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(Player.ObjectId));
    }

    // Another player in the mob's field at a position, set up as the test player is.
    private FieldPlayer AddPlayer(int objectId, Vector3 position) {
        var other = new TestGameSession(test.Options);
        other.Start();
        FieldPlayer player = other.Session.Player;
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(player, objectId);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, Field);
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        other.Session.Field = Field;
        player.Position = position;
        Field.Players[objectId] = player;
        return player;
    }

    // A straight flying path with the wave's box is swept (NpcProjectileRules.Swept): the attack range at the npc
    // takes no hit, and the shot hits the player it passes, 1,000 ahead and past the range of 300, once.
    [Test]
    public void ASweptShotHitsWhatItPassesOutsideTheRange() {
        Paths(Path(1500, 5000));
        Player.Position = new Vector3(1000, 0, 0);
        SkillRecord cast = Cast(Attack() with { MagicPathId = PathId, Arrow = Wave });

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);
        Assert.That(Health, Is.EqualTo(10000), "no range hit");

        long until = Environment.TickCount64 + 3000;
        while (Health == 10000 && Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
        // The shot flies on to its end; the pierced player is not hit again.
        long end = Environment.TickCount64 + 500;
        while (Environment.TickCount64 < end) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
        Assert.That(Health, Is.EqualTo(9700));
    }

    // A shot's step tests the player's hit box, the ride's while he rides (SkillUtils.HitShape): the wave's box (280
    // wide, to 140 off its line) flies past a player standing 200 to the side of it, missing his 70 by 70 box (from
    // 165) and touching the wide ride's (160, from 120). No target is passed, so the shot flies straight along +x.
    [TestCase(false)]
    [TestCase(true)]
    public void ASweptShotPastThePlayersSide_HitsOnlyAWideRide(bool mounted) {
        Paths(Path(1500, 5000));
        Player.Position = new Vector3(1000, 200, 0);
        Player.Rotation = Vector3.Zero;
        if (mounted) {
            RideHitBoxTests.Mount(test, RideHitBoxTests.Ride(RideHitBoxTests.Wide), Player.ObjectId);
        }
        SkillRecord cast = Cast(Attack() with { MagicPathId = PathId, Arrow = Wave });
        cast.Direction = Vector3.UnitX;

        mob.SkillState.SkillCastAttack(cast, 0, []);

        long until = Environment.TickCount64 + 1500;
        while (Health == 10000 && Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
        Assert.That(Health, Is.EqualTo(mounted ? 9700 : 10000));
    }

    // A region skill that needs no hit target (splash nonTargetActive) on an attack with a flying path lands where
    // the shot flies (NpcSplashRules.Where: Landing), once the flight's time has passed: on the cell of the actor the
    // shot is aimed at (an npc's own targets, else the nearest it reaches: Aim), else at the path's end.
    [TestCase(true)]
    [TestCase(false)]
    public void ANoTargetRegionLandsOnTheAimOrThePathsEnd(bool aimed) {
        const int regionId = 21000012;
        SkillEffectMetadata splash = Region(regionId, noTarget: true);
        MagicPath path = Path(1000, 5000);
        Paths(path);
        // In reach of the path (1,000 + 150) and past the attack's range; or out of every reach.
        Player.Position = aimed ? new Vector3(800, 100, 0) : new Vector3(0, 3000, 0);
        SkillRecord cast = Cast(Attack() with { MagicPathId = PathId, Skills = [splash] });

        mob.SkillState.SkillCastAttack(cast, 0, []);
        Assert.That(cast.SplashPlaced, Is.True);
        Assert.That(Field.DebugFieldSkills, Is.Empty, "not before the flight ends");

        long until = Environment.TickCount64 + 2000;
        while (!Field.DebugFieldSkills.Any() && Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
        Vector3 expected = aimed ? NpcSplashRules.LandPoint(Player.Position) : NpcSplashRules.EndPoint(mob.Position, mob.Rotation, path);
        Assert.That(Field.DebugFieldSkills.Select(skill => (skill.Value.Id, skill.Position)), Is.EqualTo(new[] { (regionId, expected) }));
        Assert.That(Health, Is.EqualTo(10000), "the range at the npc takes no one");
    }

    // damageByTargetMaxHp (KR 35003513: 0.25, no value or rate): each hit takes that share of the target's max health,
    // with no evasion roll, so two hits on a 10,000 health player take 5,000.
    [Test]
    public void ATargetMaxHealthShareTakesItsPartEachHit() {
        Player.Position = new Vector3(200, 0, 0);
        SkillMetadataAttack attack = Attack();
        SkillRecord cast = Cast(attack with {
            Damage = attack.Damage with { Count = 2, IsConstDamage = false, Value = 0, DamageByTargetMaxHp = 0.25f },
        });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Health, Is.EqualTo(5000));
    }

    // A critical hit fires the attacker's OnOwnerAttackCrit (eventCondition 7) as well as OnOwnerAttackHit; a normal
    // hit only the latter. The npc holds a buff whose event skill gives the hit player 90000002 on a crit, 90000003 on
    // any hit; the attack forces the crit by its compulsion (CompulsionType.Critical) and breaks super armor, so no
    // evasion roll takes the hit.
    [TestCase(true)]
    [TestCase(false)]
    public void ACriticalHitFiresTheAttackersCritEvent(bool critical) {
        BeginCondition On(EventConditionType type) => Always with {
            Owner = new BeginConditionTarget([], new BeginConditionTarget.EventCondition(type, false, [], [], []), [], [], [],
                new Dictionary<MasteryType, int>(), [], []),
        };
        SkillEffectMetadata Gives(EventConditionType type, int id) =>
            new(0, [new SkillEffectMetadata.Skill(id, 1)], new SkillEffectMetadataCondition(On(type), SkillTargetType.Owner, SkillTargetType.Target, 1, false), null);
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        AdditionalEffectMetadata Plain(int id) => BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 10000 });
        foreach (AdditionalEffectMetadata effect in new[] {
                     Plain(90000001) with { Skills = [Gives(EventConditionType.OnOwnerAttackCrit, 90000002), Gives(EventConditionType.OnOwnerAttackHit, 90000003)] },
                     Plain(90000002), Plain(90000003),
                 }) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, (short) 1), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
        mob.Buffs.AddBuff(mob, mob, 90000001, 1, Field.FieldTick);
        Player.Position = new Vector3(200, 0, 0);
        SkillMetadataAttack attack = Attack();
        SkillRecord cast = Cast(attack with {
            CompulsionTypes = critical ? [CompulsionType.Critical] : [],
            Damage = attack.Damage with { IsConstDamage = false, Value = 0, Rate = 1, SuperArmorBreak = true },
        });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        int[] held = Player.Buffs.EnumerateBuffs().Select(buff => buff.Id).Order().ToArray();
        Assert.That(held, Is.EqualTo(critical ? new[] { 90000002, 90000003 } : new[] { 90000003 }));
    }

    // A region skill of the field's skill table (no motion), and the field's region list; the splash row that places
    // it, needing a hit target or not (nonTargetActive).
    private SkillEffectMetadata Region(int regionId, bool noTarget) {
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", Any)!.GetValue(skills)!;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(regionId, (short) 1), new SkillMetadata(regionId, 1, null, property, null!,
            (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Motions = [] })]);
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
        typeof(FieldManager).GetField("fieldSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        return new SkillEffectMetadata(0, [new SkillEffectMetadata.Skill(regionId, 1)], null,
            new SkillEffectMetadataSplash(0, 0, 0, false, false, NonTargetActive: noTarget, false, false, false, null));
    }

    // A splash row that needs a hit target (Actor.TargetAttack): its region is placed on each actor the attack hit,
    // at once; an attack that hits no one places none.
    [TestCase(true)]
    [TestCase(false)]
    public void ATargetSplashIsPlacedOnEachHitActor(bool inRange) {
        const int regionId = 21000013;
        SkillEffectMetadata splash = Region(regionId, noTarget: false);
        Player.Position = inRange ? new Vector3(200, 50, 0) : new Vector3(900, 0, 0);
        SkillRecord cast = Cast(Attack() with { Skills = [splash] });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Field.DebugFieldSkills.Select(skill => (skill.Value.Id, skill.Position)),
            Is.EqualTo(inRange ? new[] { (regionId, Player.Position) } : Array.Empty<(int, Vector3)>()));
    }

    // A player's hit with an attack that has a cube magic path (the wizard's Ice Spear 10300051, path 103000511, region
    // 10300052): the client sends the region path packet where the shot ended, on a hit too, and that packet places the
    // attack's regions (SkillHandler.HandleCubeMagicPath). The hit itself places none at the target, or the target
    // gets two regions and two damage lines from one shot. Without a cube path the hit places them as before.
    [TestCase(0L)]
    [TestCase(103000511L)]
    public void APlayerHitPlacesNoRegionTheCubePathPlaces(long cubeMagicPathId) {
        const int regionId = 10300052;
        SkillEffectMetadata splash = Region(regionId, noTarget: false);
        mob.Position = new Vector3(200, 50, 0);
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty("Attack_01_A", 1, 0, false),
            [Attack() with { Skills = [splash], CubeMagicPathId = cubeMagicPathId }], new Dictionary<string, byte>());
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Motions = [motion] };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var cast = new SkillRecord(new SkillMetadata(10300051, 1, null, property, null!, level), 502, Player);
        Assert.That(cast.TrySetMotionPoint(0), Is.True);
        cast.Targets.TryAdd(mob.ObjectId, mob);

        Player.TargetAttack(cast);

        Assert.That(Field.DebugFieldSkills.Select(skill => (skill.Value.Id, skill.Position)),
            Is.EqualTo(cubeMagicPathId == 0 ? new[] { (regionId, mob.Position) } : Array.Empty<(int, Vector3)>()));
    }

    // Devorak's dark arrow (KR 50100396, Attack_02_A) has cube magic path 50000349 and the splash 99999956: KMS2 sends its
    // region as the path's 8 cells around the cell it lands on (KMS2 server, build 2546: 31 regions of 8 cells, each
    // the path's offsets). The path's entries: fire offsets only, no rotation.
    private const int CubePathId = 50000349;
    private static readonly (float X, float Y)[] DarkArrowCells = [(-150, 0), (0, 0), (0, -150), (0, -300), (150, 150), (150, 0), (150, -150), (300, -150)];

    private static MagicPath CubeCell(float x, float y, bool rotate = false) => Path(0, 0) with {
        Rotate = rotate, Direction = default, FireOffset = new Vector3(x, y, 0), DestroyTime = 0, Velocity = 0, Distance = 0,
    };

    private void CubePath(params MagicPath[] extra) => test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> {
        [CubePathId] = DarkArrowCells.Select(cell => CubeCell(cell.X, cell.Y)).ToArray(),
        [PathId] = extra,
    }));

    private static Vector3[] CellsAround(Vector3 cell) =>
        DarkArrowCells.Select(offset => cell + new Vector3(offset.X, offset.Y, 0)).ToArray();

    // An npc's target splash on an attack with a cube magic path covers the path's cells around the hit actor's cell
    // (a region of 8 points), not the one point the actor stands on; without a cube path it stays on the actor.
    [TestCase(true)]
    [TestCase(false)]
    public void AnNpcsTargetSplashCoversItsCubePathsCells(bool cube) {
        const int regionId = 99999956;
        SkillEffectMetadata splash = Region(regionId, noTarget: false);
        CubePath();
        Player.Position = new Vector3(200, 50, 0);
        SkillRecord cast = Cast(Attack() with { Skills = [splash], CubeMagicPathId = cube ? CubePathId : 0 });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        FieldSkill[] regions = Field.DebugFieldSkills.ToArray();
        Assert.That(regions.Select(skill => skill.Value.Id), Is.EqualTo(new[] { regionId }));
        Assert.That(regions[0].Points, Is.EqualTo(cube ? CellsAround(new Vector3(150, 0, 0)) : new[] { Player.Position }));
    }

    // A no-target region that lands where the shot flies covers the cube path's cells around the landing cell too.
    [Test]
    public void ALandedRegionCoversItsCubePathsCells() {
        const int regionId = 99999956;
        SkillEffectMetadata splash = Region(regionId, noTarget: true);
        CubePath(Path(1000, 5000));
        Player.Position = new Vector3(800, 100, 0);
        SkillRecord cast = Cast(Attack() with { MagicPathId = PathId, CubeMagicPathId = CubePathId, Skills = [splash] });

        mob.SkillState.SkillCastAttack(cast, 0, []);
        long until = Environment.TickCount64 + 2000;
        while (!Field.DebugFieldSkills.Any() && Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }

        FieldSkill[] regions = Field.DebugFieldSkills.ToArray();
        Assert.That(regions.Select(skill => skill.Value.Id), Is.EqualTo(new[] { regionId }));
        Assert.That(regions[0].Points, Is.EqualTo(CellsAround(NpcSplashRules.LandPoint(Player.Position))));
    }

    // On a map with collision each cell stands on its own column's floor, within 600 up or down; a cell with no floor
    // there is left out (KMS2 sends such regions with 7 or 4 cells). Floor at 0 over x and y from -1,125 to 1,125, one
    // column raised to 450, one with no floor.
    [Test]
    public void ACubeRegionsCellsStandOnTheirOwnFloor() {
        const int regionId = 99999956;
        SkillEffectMetadata splash = Region(regionId, noTarget: false);
        CubePath();
        var cells = new List<(int, int, int)>();
        for (int x = -7; x <= 7; x++) {
            for (int y = -7; y <= 7; y++) {
                if ((x, y) == (1, -2)) {
                    continue; // no floor under (150, -300)
                }
                cells.Add((x, y, -1));
                if ((x, y) == (3, -1)) {
                    cells.AddRange([(x, y, 0), (x, y, 1), (x, y, 2)]); // (450, -150) rises to 450
                }
            }
        }
        typeof(Navigation).GetProperty("Collision")!.SetValue(Field.Navigation, new FieldCollision(cells, [], []));
        Player.Position = new Vector3(200, 50, 0);
        SkillRecord cast = Cast(Attack() with { Skills = [splash], CubeMagicPathId = CubePathId });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        FieldSkill[] regions = Field.DebugFieldSkills.ToArray();
        Assert.That(regions.Select(skill => skill.Value.Id), Is.EqualTo(new[] { regionId }));
        Vector3[] expected = CellsAround(new Vector3(150, 0, 0))
            .Where(cell => cell is not { X: 150, Y: -300 })
            .Select(cell => cell is { X: 450, Y: -150 } ? cell with { Z = 450 } : cell).ToArray();
        Assert.That(regions[0].Points, Is.EqualTo(expected));
    }

    // targetNpcID: 50001412 (KR: its proc's target must be npc 23000116, 23000117 or 23000118) holds only on those
    // npcs; a player target is not asked.
    [Test]
    public void TargetNpcIds_HoldOnlyOnTheListedNpcs() {
        BeginCondition listed = BeginConditionRowTests.Plain with { Target = BeginConditionRowTests.Side(npcIds: [23000116, 23000117, 23000118]) };
        BeginCondition own = BeginConditionRowTests.Plain with { Target = BeginConditionRowTests.Side(npcIds: [MobId]) };

        Assert.That(listed.Check(Player, Player, mob), Is.False);
        Assert.That(own.Check(Player, Player, mob), Is.True);
        Assert.That(listed.Check(Player, Player, Player), Is.True);
    }

    // splashActiveSkillID (KR: the priest heal 10400071 names 10400292): a hit of the attack fires the attacker's own
    // regions of those skills that fire only when made to, so the next invoke within the region's 100 ms invoke cool
    // time finds it spent. An attack that names none, or that hits no one, leaves it ready.
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void AHitFiresTheAttackersManualRegions(bool names, bool inRange) {
        const int region = 10400292;
        ManualSplashTests.Place(Field, 900, mob, ManualSplashTests.Skill(region, true));
        Player.Position = inRange ? new Vector3(200, 50, 0) : new Vector3(900, 0, 0);
        SkillRecord cast = Cast(Attack() with { SplashActiveSkillIds = names ? [region] : [] });

        mob.SkillState.SkillCastAttack(cast, 0, []);

        Assert.That(Field.InvokeSplashes(mob, [region]), Is.EqualTo(names && inRange ? 0 : 1));
    }

    // A blocked hit fires the holder's OnBlock (eventCondition 2; KR 10100162 gives 10100124 on it) and not OnAttacked,
    // and no hit event of the attacker's. The player holds a block of rate 1 (KR 10100081: compulsion type 3, rate 1)
    // and a buff whose event skills give the attacking npc 90000005 on a block, 90000006 on a hit.
    [TestCase(true)]
    [TestCase(false)]
    public void ABlockedHitFiresTheHoldersBlockEvent(bool block) {
        BeginCondition On(EventConditionType type) => Always with {
            Owner = new BeginConditionTarget([], new BeginConditionTarget.EventCondition(type, false, [], [], []), [], [], [],
                new Dictionary<MasteryType, int>(), [], []),
        };
        SkillEffectMetadata Gives(EventConditionType type, int id) =>
            new(0, [new SkillEffectMetadata.Skill(id, 1)], new SkillEffectMetadataCondition(On(type), SkillTargetType.Owner, SkillTargetType.Target, 1, false), null);
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        AdditionalEffectMetadata Plain(int id) => BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 10000 });
        AdditionalEffectMetadata blocker = Plain(10100081);
        foreach (AdditionalEffectMetadata effect in new[] {
                     blocker with { Status = blocker.Status with { Compulsion = new AdditionalEffectMetadataStatus.CompulsionEvent(BuffCompulsionEventType.BlockChance, 1, []) } },
                     Plain(10100162) with { Skills = [Gives(EventConditionType.OnBlock, 90000005), Gives(EventConditionType.OnAttacked, 90000006)] },
                     Plain(90000005), Plain(90000006),
                 }) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, (short) 1), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
        Player.Buffs.AddBuff(Player, Player, 10100162, 1, Field.FieldTick);
        if (block) {
            Player.Buffs.AddBuff(Player, Player, 10100081, 1, Field.FieldTick);
        }
        Player.Position = new Vector3(200, 0, 0);
        SkillMetadataAttack attack = Attack();
        SkillRecord cast = Cast(attack with { Damage = attack.Damage with { IsConstDamage = false, Value = 0, Rate = 1, SuperArmorBreak = true } });
        long before = Health;

        mob.SkillState.SkillCastAttack(cast, 0, []);

        int[] held = mob.Buffs.EnumerateBuffs().Select(buff => buff.Id).Order().ToArray();
        Assert.That(held, Is.EqualTo(block ? new[] { 90000005 } : new[] { 90000006 }));
        Assert.That(Health, block ? Is.EqualTo(before) : Is.LessThan(before));
    }

    // A Chain arrow on a path (BounceChain), one that needs a target (nonTarget 0) so the path names it: the path's target packet
    // draws the bounce from its target on to the next one in the bounce radius, a record chained after the path's own.
    // Here the npc's friendly attack aims at a second npc 200 ahead, and a third 200 past it is the bounce; with no
    // bounce the packet names the aimed npc alone.
    [TestCase(true)]
    [TestCase(false)]
    public void AChainArrowsPathTargetDrawsItsBounce(bool chain) {
        Paths(Path(0, 0));
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        FieldNpc aimed = Field.SpawnNpc(metadata!, new Vector3(0, 200, 0), Vector3.Zero)!;
        FieldNpc next = Field.SpawnNpc(metadata!, new Vector3(0, 400, 0), Vector3.Zero)!;
        Player.Position = new Vector3(5000, 0, 0);
        var arrow = NoArrow with { Overlap = true, BounceType = chain ? BounceType.Chain : BounceType.None, BounceCount = 2, BounceRadius = 300 };
        SkillRecord cast = Cast(Attack(apply: ApplyTargetType.Friendly) with { MagicPathId = PathId, Arrow = arrow });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [aimed]);

        byte[] packet = TargetPackets(test.TakeSent()).Single();
        bool Names(int objectId) => Enumerable.Range(0, packet.Length - 3).Any(i => BitConverter.ToInt32(packet, i) == objectId);
        Assert.That(Names(aimed.ObjectId), Is.True);
        Assert.That(Names(next.ObjectId), Is.EqualTo(chain));
    }

    // An attack on friends is aimed at the friend its range takes, not at the npc's battle target (the hostile actor
    // the AI passes in), and its path's record names that friend whether or not its arrow overlaps (NpcFriendlyAim):
    // the cast turns to the friend, and the hit is the friend's, not the player's.
    [TestCase(false)]
    [TestCase(true)]
    public void AnAttackOnFriendsAimsAtTheFriendItsRangeTakes(bool overlap) {
        Paths(Path(2200, 1200) with { ControlValue0 = new Vector3(0, 0.8f, 750), ControlValue1 = new Vector3(0, 0.8f, 750) });
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        FieldNpc friend = Field.SpawnNpc(metadata!, new Vector3(0, 800, 0), Vector3.Zero)!;
        Player.Position = new Vector3(800, 0, 0);
        SkillRecord cast = Cast(Attack(distance: 1000, apply: ApplyTargetType.Friendly) with {
            MagicPathId = PathId, Arrow = NoArrow with { Overlap = overlap },
        });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(friend.ObjectId));
        Assert.That(cast.Direction.X, Is.EqualTo(0).Within(1e-3));
        Assert.That(cast.Direction.Y, Is.GreaterThan(0.99f));
        Assert.That(cast.Targets.Keys, Is.EqualTo(new[] { friend.ObjectId }));
        Assert.That(Health, Is.EqualTo(10000));
    }

    // The heal of the Shadow Altar's juniors (KR skill 50100080 level 2: an arrow attack, method type 1, with a friendly
    // cylinder of 5000 and height 100 raised 350, target count 1, magic path 5427), at the spots of a KMS2 run: the caster at (900, -2250), a
    // second junior at (1500, -1350), the boss at (2320, -2265). The KMS2 record names the boss (uid
    // caster << 32 | 5) and its hit lands on the boss. The nearer junior (capsule height 160) stands below the raised
    // range; the boss (capsule height 450) reaches it.
    [Test]
    public void TheJuniorsHealAimsAtTheBossAsKms2Does() {
        Paths(Path(2200, 1200) with {
            FireOffset = new Vector3(0, -6, 60), Direction = new Vector3(0, 1, -0.1f),
            ControlValue0 = new Vector3(0, 0.8f, 750), ControlValue1 = new Vector3(0, 0.8f, 750),
        });
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        NpcMetadata Sized(float radius, float height) =>
            metadata! with { Property = metadata.Property with { Capsule = new NpcMetadataCapsule(radius, height) } };
        FieldNpc junior = Field.SpawnNpc(Sized(50, 160), new Vector3(600, 900, 0), Vector3.Zero)!;
        FieldNpc boss = Field.SpawnNpc(Sized(170, 450), new Vector3(1420, -15, 0), Vector3.Zero)!;
        Player.Position = new Vector3(-400, 300, 0);
        SkillMetadataAttack attack = Attack(targetCount: 1, distance: 5000, apply: ApplyTargetType.Friendly);
        SkillRecord cast = Cast(attack with {
            MagicPathId = PathId, AttackMethodType = 1,
            Range = attack.Range with { Height = 100, RangeOffset = new Vector3(0, 0, 350) },
        });
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(boss.ObjectId));
        Vector3 toBoss = Vector3.Normalize(boss.Position - mob.Position);
        Assert.That(Vector3.Dot(cast.Direction, toBoss), Is.GreaterThan(0.9999f));
        Assert.That(cast.Targets.Keys, Is.EqualTo(new[] { boss.ObjectId }));
        Assert.That(cast.Targets.ContainsKey(junior.ObjectId), Is.False);
        Assert.That(Health, Is.EqualTo(10000));
    }

    // An arrow attack on friends (method type 1) with a sideways range offset and target count 1 takes the friend
    // nearest to its placed area, not the one nearest to the caster: its order is measured from the area it searches.
    // The npc faces +y at the origin, so the offset of 400 along x places the cylinder of 300 at (-400, 0). The near
    // friend at (-150, 0) is 150 from the npc and 250 from the area; the far one at (-600, 0) is 600 and 200.
    [Test]
    public void AnOffsetArrowAttackOnFriendsTakesTheFriendNearestToItsArea() {
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        NpcMetadata small = metadata! with { Property = metadata.Property with { Capsule = new NpcMetadataCapsule(10, 100) } };
        FieldNpc near = Field.SpawnNpc(small, new Vector3(-150, 0, 0), Vector3.Zero)!;
        FieldNpc far = Field.SpawnNpc(small, new Vector3(-600, 0, 0), Vector3.Zero)!;
        Player.Position = new Vector3(3000, 3000, 0);
        SkillMetadataAttack attack = Attack(targetCount: 1, distance: 300, apply: ApplyTargetType.Friendly);
        SkillRecord cast = Cast(attack with {
            AttackMethodType = 1,
            Range = attack.Range with { RangeOffset = new Vector3(400, 0, 0) },
        });

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        Assert.That(cast.Targets.Keys, Is.EqualTo(new[] { far.ObjectId }));
        Assert.That(cast.Targets.ContainsKey(near.ObjectId), Is.False);
    }

    // A no-target region's landing takes the aim of its path's own index, as the target packet gives each path its
    // target (NpcProjectileRules.PathTargets): the npc's given target fills a lone flying path's aim at once (no search),
    // and lands the region on its cell; behind a path that does not fly, the one aim is that path's, and the flying
    // path's region lands at its end. A path that does not fly lands no region.
    [TestCase(false)]
    [TestCase(true)]
    public void ANoTargetRegionTakesTheAimOfItsPathsIndex(bool behindAStill) {
        const int regionId = 21000012;
        SkillEffectMetadata splash = Region(regionId, noTarget: true);
        MagicPath path = Path(1000, 5000);
        if (behindAStill) {
            Paths(Path(0, 0), path);
        } else {
            Paths(path);
        }
        Player.Position = new Vector3(800, 100, 0);
        SkillRecord cast = Cast(Attack() with { MagicPathId = PathId, Skills = [splash] });

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        long until = Environment.TickCount64 + 2000;
        while (!Field.DebugFieldSkills.Any() && Environment.TickCount64 < until) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
        Vector3 expected = behindAStill ? NpcSplashRules.EndPoint(mob.Position, mob.Rotation, path) : NpcSplashRules.LandPoint(Player.Position);
        Assert.That(Field.DebugFieldSkills.Select(skill => (skill.Value.Id, skill.Position)), Is.EqualTo(new[] { (regionId, expected) }));
    }

    private long HealthOf(IActor target) => target.Stats.Values[BasicAttribute.Health].Current;

    // Steps the field until the shots have flown (a 1,500 flight at 5,000 a second takes 300 ms).
    private void Fly(int ms = 800) {
        long end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
    }

    // An attack on friends whose range takes its caster first (includeCaster 1, as KR 40199011 and 70000137) aims
    // past the caster: the caster's own spot gives a shot no aim, so the cast turns to the friend behind it and a swept
    // shot flies to the friend instead of ending at the caster's feet. The record names that friend for an arrow that
    // needs a target; a swept shot's arrow (nonTarget 1) names none and flies its whole path. The range hit of an
    // attack that is not swept still takes the caster as includeCaster asks.
    [TestCase(false)]
    [TestCase(true)]
    public void AnAttackOnFriendsThatTakesItsCasterAimsPastIt(bool swept) {
        Paths(swept ? Path(1500, 5000) : Path(2200, 1200) with { ControlValue0 = new Vector3(0, 0.8f, 750), ControlValue1 = new Vector3(0, 0.8f, 750) });
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        FieldNpc friend = Field.SpawnNpc(metadata!, new Vector3(0, 800, 0), Vector3.Zero)!;
        Player.Position = new Vector3(800, 0, 0);
        SkillMetadataAttack attack = Attack(targetCount: 2, distance: 1000, apply: ApplyTargetType.Friendly);
        SkillRecord cast = Cast(attack with {
            MagicPathId = PathId, Arrow = swept ? Wave : NoArrow,
            Range = attack.Range with { IncludeCaster = IncludeCasterType.Priority },
        });
        long friendHealth = HealthOf(friend);
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(swept ? 0 : friend.ObjectId));
        Assert.That(cast.Direction.Y, Is.GreaterThan(0.99f));
        if (swept) {
            Fly();
            Assert.That(HealthOf(friend), Is.LessThan(friendHealth), "the shot reaches the friend");
        } else {
            Assert.That(cast.Targets.Keys, Is.EquivalentTo(new[] { mob.ObjectId, friend.ObjectId }));
        }
        Assert.That(Health, Is.EqualTo(10000));
    }

    // An attack on friends with no friend in its range names no target, keeps the cast's direction and hits no one.
    [Test]
    public void AnAttackOnFriendsWithNoFriendInRangeNamesNoTarget() {
        Paths(Path(2200, 1200) with { ControlValue0 = new Vector3(0, 0.8f, 750), ControlValue1 = new Vector3(0, 0.8f, 750) });
        Player.Position = new Vector3(800, 0, 0);
        SkillRecord cast = Cast(Attack(distance: 1000, apply: ApplyTargetType.Friendly) with { MagicPathId = PathId });
        Vector3 direction = cast.Direction;
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(0));
        Assert.That(cast.Direction, Is.EqualTo(direction));
        Assert.That(cast.Targets, Is.Empty);
        Assert.That(Health, Is.EqualTo(10000));
    }

    // An attack on friends whose arrow needs no target (nonTarget 1, as KR 60300006 and 35003503: piercing swept
    // waves) names none, as the client's casts of such arrows never do: the wave flies its whole distance toward the
    // friend its range takes and pierces every friend on its line, not only the first.
    [Test]
    public void AFriendlyNonTargetWaveFliesPastTheFirstFriend() {
        Paths(Path(1500, 5000));
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        FieldNpc near = Field.SpawnNpc(metadata!, new Vector3(0, 300, 0), Vector3.Zero)!;
        FieldNpc far = Field.SpawnNpc(metadata!, new Vector3(0, 1100, 0), Vector3.Zero)!;
        Player.Position = new Vector3(800, 0, 0);
        SkillRecord cast = Cast(Attack(distance: 500, apply: ApplyTargetType.Friendly) with {
            MagicPathId = PathId, Arrow = Wave with { Overlap = false },
        });
        long nearHealth = HealthOf(near);
        long farHealth = HealthOf(far);
        test.TakeSent();

        mob.SkillState.SkillCastAttack(cast, 0, [Player]);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(0));
        Assert.That(cast.Direction.Y, Is.GreaterThan(0.99f));
        Fly();
        Assert.That(HealthOf(near), Is.LessThan(nearHealth), "the first friend");
        Assert.That(HealthOf(far), Is.LessThan(farHealth), "the friend past it");
        Assert.That(Health, Is.EqualTo(10000));
    }

    // An npc on the players' side (friendly above 0, as a cannon a player fires) has the players as its friends: its
    // attack on friends aims at the player its range takes.
    [Test]
    public void APlayerSideNpcsAttackOnFriendsAimsAtThePlayer() {
        Paths(Path(2200, 1200) with { ControlValue0 = new Vector3(0, 0.8f, 750), ControlValue1 = new Vector3(0, 0.8f, 750) });
        Field.NpcMetadata.TryGet(MobId, out NpcMetadata? metadata);
        FieldNpc ally = Field.SpawnNpc(metadata! with { Basic = metadata.Basic with { Friendly = 2 } }, new Vector3(-2000, 0, 0), Vector3.Zero)!;
        Player.Position = new Vector3(-2000, 600, 0);
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty("Attack_01_A", 1, 0, false),
            [Attack(distance: 1000, apply: ApplyTargetType.Friendly) with { MagicPathId = PathId }], new Dictionary<string, byte>());
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Motions = [motion] };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var cast = new SkillRecord(new SkillMetadata(SkillId, 1, null, property, null!, level), 503, ally);
        Assert.That(cast.TrySetMotionPoint(0), Is.True);
        test.TakeSent();

        ally.SkillState.SkillCastAttack(cast, 0, []);

        byte[] record = TargetPackets(test.TakeSent()).Single();
        Assert.That(BitConverter.ToInt32(record, record.Length - 6), Is.EqualTo(Player.ObjectId));
        Assert.That(cast.Direction.Y, Is.GreaterThan(0.99f));
        Assert.That(cast.Targets.Keys, Is.EqualTo(new[] { Player.ObjectId }));
    }
}
