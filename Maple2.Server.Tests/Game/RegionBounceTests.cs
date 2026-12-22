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

// A region skill whose attack's arrow bounces (Storm Whip 10900226) or pierces (10100203, 10200236, 60128001): who
// hits, how often, in which order, and the packets.
public class RegionBounceTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MobId = 21000001;
    private const long PathId = 10900226;
    private const int OnHit = 10900227;
    private FieldNpc mob = null!;
    private FieldNpc second = null!;
    private FieldPlayer Player => test.Session.Player;

    private static readonly AdditionalEffectMetadataProperty Plain = DisabledBuffTests.Property with { DurationTick = 60000, MaxCount = 99 };
    private static readonly BeginCondition Always = new(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
        new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);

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
        second = Field.SpawnNpc(metadata!, new Vector3(150, 0, 0), Vector3.Zero)!;
        // The test player's object id is its character's (1), as is the field's first npc's: a field never gives two
        // actors one id, and a swept shot's search leaves out the caster's id.
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(Player, mob.ObjectId + 1000);

        // The effect the attacks give to what they hit.
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        AdditionalEffectMetadata effect = BuffAttributeTests.Effect(OnHit, Plain);
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);

        Stat health = Player.Stats.Values[BasicAttribute.Health];
        health.AddTotal(10000 - health.Total);
        health.Add(10000 - health.Current);
    }

    private static readonly SkillMetadataArrow Pierce = new(Overlap: true, Explosion: false, RayPhysXTest: false,
        NonTarget: SkillTargetType.Owner, BounceType: BounceType.Pierce, BounceCount: 8, BounceRadius: 0, BounceOverlap: false,
        Collision: new Vector3(500, 150, 250), CollisionAdd: new Vector3(0, 0, 50), RayType: 0);

    private static readonly SkillEffectMetadata GiveOnHit = new(0, [new SkillEffectMetadata.Skill(OnHit, 1)],
        new SkillEffectMetadataCondition(Always, SkillTargetType.Owner, SkillTargetType.Target, 1, false), null);

    private static SkillMetadataArrow ChainArrow(int bounces, bool overlap) => new(Overlap: false, Explosion: false, RayPhysXTest: false,
        NonTarget: SkillTargetType.Owner, BounceType: BounceType.Chain, BounceCount: bounces, BounceRadius: 300, BounceOverlap: overlap,
        Collision: new Vector3(100, 100, 100), CollisionAdd: default, RayType: 0);

    private static SkillMetadata Skill(SkillMetadataArrow arrow, SkillEffectMetadata[]? onDamage = null) {
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            Point = "p0", TargetCount = 1, CompulsionTypes = [], Skills = [], SkillsOnDamage = onDamage ?? [], MagicPathId = PathId,
            Arrow = arrow,
            Range = new SkillMetadataRange(SkillRegion.Cylinder, 300, 150, 0, 0, 0, Vector3.Zero, Vector3.Zero,
                IncludeCasterType.Exclude, ApplyTargetType.Hostile, SkillTargetType.None),
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 300,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, false), [attack], new Dictionary<string, byte>());
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with { Motions = [motion] };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(10900226, 1, null, property, null!, level);
    }

    private static MagicPath Path(float distance, float velocity, int piercingInterval = 0) {
        return new MagicPath(Align: false, AlignHeight: 0, Rotate: true, IgnoreAdjust: false, ExplosionByDestroy: true,
            CatmullRom: false, IgnorePhysXTestInitPosition: false, IgnoreCancelAtSpawnTime: false,
            Direction: new Vector3(0, 1, 0), FireOffset: default, FireFixed: default, ControlValue0: default,
            ControlValue1: default, ControlEndOffsetValue: default, TraceTargetOffset: false, TraceTargetDuration: 0,
            Velocity: velocity, Distance: distance, RotateZDegree: 0, LifeTime: 0, DelayTime: 0, SpawnTime: 0,
            DestroyTime: 0.1f, ControlRate: 0, LookAtType: 0, PiercingAttackInterval: piercingInterval, PiercingAttackMaxTargetCount: 8,
            NonTargetMoveDistance: 0, MoveEndHoldDuration: 0);
    }

    private void Paths(params MagicPath[] paths) =>
        test.SetTable(new MagicPathTable(new Dictionary<long, IReadOnlyList<MagicPath>> { [PathId] = paths }));

    // The region, fired once.
    private FieldSkill Fire(SkillMetadata skill, Vector3 position = default) {
        Player.Position = new Vector3(-100, 0, 0);
        test.TakeSent();
        var region = new FieldSkill(Field, 905, Player, skill, 100, 1, position) { Position = position };
        region.Update(Field.FieldTick + 100);
        return region;
    }

    // The field's scheduled work for the time given.
    private void RunFor(int milliseconds) {
        long end = Environment.TickCount64 + milliseconds;
        while (Environment.TickCount64 < end) {
            Field.Scheduler.InvokeAll();
            System.Threading.Thread.Sleep(10);
        }
    }

    private static string Dealers(FieldNpc npc) => string.Join(",", npc.DamageByDealer.Select(d => $"{d.ObjectId}:{d.Damage}"));

    private static int Stacks(FieldNpc npc) => npc.Buffs.EnumerateBuffs(OnHit).Sum(buff => buff.Stacks);

    private List<byte[]> DamagePackets(params byte[] modes) => test.TakeSent()
        .Where(packet => TestGameSession.Op(packet) == SendOp.SkillDamage && modes.Contains(packet[2])).ToList();

    // Mode 0: the records (prev uid, uid, target, unknown, index), after op, mode, cast uid, caster, skill, level,
    // motion, attack, position, direction and fromServer.
    private static List<(long Prev, long Uid, int Target, int Path, int Index)> Records(byte[] packet) {
        const int header = 2 + 1 + 8 + 4 + 4 + 2 + 1 + 1 + 6;
        // The size of the direction is what is left over: the records are 22 bytes each.
        int count = (packet.Length - header) / 22;
        int start = packet.Length - count * 22;
        Assert.That(packet[start - 1], Is.EqualTo(count), "the record count");
        return Enumerable.Range(0, count).Select(i => start + i * 22).Select(at => (BitConverter.ToInt64(packet, at),
            BitConverter.ToInt64(packet, at + 8), BitConverter.ToInt32(packet, at + 16), (int) packet[at + 20], (int) packet[at + 21])).ToList();
    }

    // Mode 1: target uid, caster, and the one target.
    private static (long Uid, int Caster, int Target) Hit(byte[] packet) {
        const int targets = 2 + 1 + 8 + 8 + 4 + 4 + 2 + 1 + 1 + 6 + 6;
        Assert.That(packet[targets], Is.EqualTo(1), "one object for each damage packet");
        return (BitConverter.ToInt64(packet, 11), BitConverter.ToInt32(packet, 19), BitConverter.ToInt32(packet, targets + 1));
    }

    // A player's region with a chain arrow, two mobs in reach: each mob is hit once, by the player, however often the
    // chain comes back to it.
    [TestCase(false)]
    [TestCase(true)]
    public void Chain_HitsEachTargetOnce_ByItsCaster(bool overlap) {
        Fire(Skill(ChainArrow(4, overlap)));
        Assert.That((Dealers(mob), Dealers(second)), Is.EqualTo(($"{Player.ObjectId}:300", $"{Player.ObjectId}:300")));
        Assert.That(Player.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(10000), "nobody hits the player");
    }

    // The packets of the official server for 10900226 with two mobs: A,B,A,B,A linked, the region packet with nobody,
    // then one damage packet for each mob with the uid of its first record.
    [Test]
    public void Chain_SendsTheLinkedTargets_TheEmptyRegion_ThenOneDamageForEachTarget() {
        FieldSkill region = Fire(Skill(ChainArrow(4, true)));
        List<byte[]> sent = DamagePackets(0, 1, 5);
        Assert.That(sent.Select(packet => (int) packet[2]), Is.EqualTo(new[] { 0, 5, 1, 1 }));

        long root = (long) region.ObjectId << 32;
        Assert.That(Records(sent[0]), Is.EqualTo(new[] {
            (0L, root | 2, mob.ObjectId, 0, 0), (root | 2, root | 3, second.ObjectId, 0, 1), (root | 3, root | 4, mob.ObjectId, 0, 2),
            (root | 4, root | 5, second.ObjectId, 0, 3), (root | 5, root | 6, mob.ObjectId, 0, 4),
        }));
        Assert.That(sent[1][^1], Is.Zero, "the region packet names nobody");
        Assert.That(Hit(sent[2]), Is.EqualTo((root | 2, Player.ObjectId, mob.ObjectId)));
        Assert.That(Hit(sent[3]), Is.EqualTo((root | 3, Player.ObjectId, second.ObjectId)));
    }

    // Nobody in reach: one record without a target (244 captured packets), and the region packet.
    [Test]
    public void Chain_WithNobodyInReach_SendsOneRecordWithoutATarget() {
        FieldSkill region = Fire(Skill(ChainArrow(4, true)), new Vector3(5000, 5000, 0));
        List<byte[]> sent = DamagePackets(0, 1, 5);
        Assert.That(sent.Select(packet => (int) packet[2]), Is.EqualTo(new[] { 0, 5 }));
        Assert.That(Records(sent[0]), Is.EqualTo(new[] { (0L, (long) region.ObjectId << 32 | 2, 0, 0, 0) }));
    }

    // The effects on damage reach each mob once for the fire, not once for each bounce.
    [Test]
    public void Chain_GivesItsEffectsOnce() {
        Fire(Skill(ChainArrow(4, true), [GiveOnHit]));
        Assert.That((Stacks(mob), Stacks(second)), Is.EqualTo((1, 1)));
    }

    // With a flight path the hits land as the shot arrives, the first target's before the bounce's.
    [Test]
    public void Chain_WithAPath_HitsWhenTheShotArrives() {
        Paths(Path(750, 500));
        second.Position = new Vector3(250, 0, 0);
        Fire(Skill(ChainArrow(1, false), [GiveOnHit]), new Vector3(-150, 0, 0));
        Assert.That((Dealers(mob), Dealers(second)), Is.EqualTo(("", "")), "the shot is on its way (300 ms)");
        Assert.That(DamagePackets(0, 1, 5).Select(packet => (int) packet[2]), Is.EqualTo(new[] { 0, 5 }));

        Field.Scheduler.Start();
        long until = Environment.TickCount64 + 5000;
        while (Dealers(mob) == "" && Environment.TickCount64 < until) {
            RunFor(10);
        }
        Assert.That((Dealers(mob), Dealers(second)), Is.EqualTo(($"{Player.ObjectId}:300", "")), "the bounce flies 500 ms more");
        RunFor(800);
        Assert.That(Dealers(second), Is.EqualTo($"{Player.ObjectId}:300"));
        Assert.That((Stacks(mob), Stacks(second)), Is.EqualTo((1, 1)));
    }

    // A mob that dies while the shot is on its way takes no hit.
    [Test]
    public void Chain_WithAPath_ADeadTargetTakesNoHit() {
        Paths(Path(750, 500));
        Fire(Skill(ChainArrow(1, false)), new Vector3(-150, 0, 0));
        typeof(Actor<Npc>).GetProperty("IsDead", Any)!.SetValue(mob, true);
        Field.Scheduler.Start();
        RunFor(1000);
        Assert.That((Dealers(mob), Dealers(second)), Is.EqualTo(("", $"{Player.ObjectId}:300")));
    }

    // A piercing region flies the way it faces: it hits both mobs on its line, each once, by the player; the target
    // packet names the path and no target.
    [Test]
    public void Pierce_HitsWhatItsPathPasses_Once_ByItsCaster() {
        Paths(Path(900, 3000));
        mob.Position = new Vector3(0, 200, 0);
        second.Position = new Vector3(0, 700, 0);
        FieldSkill region = Fire(Skill(Pierce, [GiveOnHit]));
        List<byte[]> sent = DamagePackets(0, 1, 5);
        long root = (long) region.ObjectId << 32;
        Assert.That(sent.Select(packet => (int) packet[2]), Is.EqualTo(new[] { 0, 5 }));
        Assert.That(Records(sent[0]), Is.EqualTo(new[] { (0L, root | 2, 0, 0, 0) }));

        Field.Scheduler.Start();
        RunFor(900);
        Assert.That((Dealers(mob), Dealers(second)), Is.EqualTo(($"{Player.ObjectId}:300", $"{Player.ObjectId}:300")));
        Assert.That((Stacks(mob), Stacks(second)), Is.EqualTo((1, 1)));
        Assert.That(DamagePackets(1).Select(Hit).Select(hit => (hit.Uid, hit.Caster)).Distinct(), Is.EqualTo(new[] { (root | 2, Player.ObjectId) }));
    }

    // One target record for each path, numbered, as captured for 60128001 (three paths).
    [Test]
    public void Pierce_NamesEachPath() {
        Paths(Path(900, 3000), Path(900, 3000), Path(900, 3000));
        FieldSkill region = Fire(Skill(Pierce), new Vector3(5000, 5000, 0));
        long root = (long) region.ObjectId << 32;
        Assert.That(Records(DamagePackets(0).Single()), Is.EqualTo(new[] {
            (0L, root | 2, 0, 0, 0), (0L, root | 3, 0, 1, 0), (0L, root | 4, 0, 2, 0),
        }));
    }
}
