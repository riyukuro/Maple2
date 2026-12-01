using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// What an attack's flags make a hit on a player do; the client loads both and never reads them.
// damageEventDisable (SkillDamage::Load, skillattackdata.cpp:290): a hit that carries it fires none of the hit events.
// Shaped on the Thief's 10700301, whose OnOwnerAttackHit proc casts 10700302, a hit that carries it: without it, the
// proc's own hit would fire the proc again.
// releaseObjectWeaponOnHit (skillattackdata.cpp:587, 1 when not given): a hit makes its target let go of the object
// weapon it holds unless the attack gives 0.
public class HitRuleTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int OwnerProc = 10700301, OwnerProcBuff = 10700399, AttackedProc = 10500281, AttackedProcBuff = 10500282;

    private TestGameSession test = null!;
    private FieldManager Field => test.Session.Field!;
    private FieldPlayer Player => test.Session.Player;
    private FieldActor Attacker => Field.FieldActor;

    private static readonly AdditionalEffectMetadataProperty Plain = DisabledBuffTests.Property with { DurationTick = 10000 };

    private static BeginCondition Always => new(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
        new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);

    private static BeginConditionTarget Block(EventConditionType type) =>
        new([], new BeginConditionTarget.EventCondition(type, false, [], [], []), [], [], [], new Dictionary<MasteryType, int>(), [], []);

    // A held effect whose event skill puts the buff on its holder or, as 10700301 (skillTarget 2), on the event's target.
    private static AdditionalEffectMetadata Proc(int id, EventConditionType type, int buff, SkillTargetType target) =>
        BuffAttributeTests.Effect(id, Plain) with {
            Skills = [new SkillEffectMetadata(0, [new SkillEffectMetadata.Skill(buff, 1)], new SkillEffectMetadataCondition(Always with {
                Owner = Block(type),
            }, SkillTargetType.Owner, target, 0, false), null)],
        };

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        foreach (AdditionalEffectMetadata effect in new[] { BuffAttributeTests.Effect(OwnerProcBuff, Plain), BuffAttributeTests.Effect(AttackedProcBuff, Plain) }) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        }
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(Field, new FieldActor(Field, 99, Field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, Field);
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(Player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(Player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(Player, new RegenClock());
        Stat health = Player.Stats.Values[BasicAttribute.Health];
        health.AddTotal(10000 - health.Total);
        health.Add(10000 - health.Current);
        test.TakeSent();
        Hold(Attacker, Proc(OwnerProc, EventConditionType.OnOwnerAttackHit, OwnerProcBuff, SkillTargetType.Target));
        Hold(Player, Proc(AttackedProc, EventConditionType.OnAttacked, AttackedProcBuff, SkillTargetType.Owner));
    }

    [TearDown]
    public void TearDown() => Attacker.Dispose();

    private static void Hold(IActor holder, AdditionalEffectMetadata metadata) {
        Buff buff = DisabledBuffTests.Held(metadata, enabled: true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(buff, holder);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(buff, holder);
        var buffs = (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(holder.Buffs)!;
        buffs.GetOrAdd(metadata.Id, _ => []).Add(buff);
    }

    // A normal hit of 10 from the attacker, with or without damageEventDisable and releaseObjectWeaponOnHit 0.
    private void Hit(bool eventDisable, bool keepObjectWeapon = false) {
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(10700302, 1, null, property, null!, null!);
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 10,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null, DamageEventDisable: eventDisable),
            KeepObjectWeaponOnHit = keepObjectWeapon,
        };
        var record = new DamageRecord(skill, attack) { SkillId = 10700302 };
        Player.ApplyDamage(Attacker, record, attack);
        Assert.That(record.Targets[Player.ObjectId].Damage.Select(hit => hit.Type), Is.EqualTo(new[] { DamageType.Normal }), "the hit lands");
    }

    [Test]
    public void AHit_FiresTheOwnerHitAndAttackedProcs() {
        Hit(eventDisable: false);
        Assert.Multiple(() => {
            Assert.That(Player.Buffs.EnumerateBuffs(OwnerProcBuff).Count(), Is.EqualTo(1));
            Assert.That(Player.Buffs.EnumerateBuffs(AttackedProcBuff).Count(), Is.EqualTo(1));
        });
    }

    [Test]
    public void AHitWithDamageEventDisable_FiresNoHitEvent() {
        Hit(eventDisable: true);
        Assert.Multiple(() => {
            Assert.That(Player.Buffs.EnumerateBuffs(OwnerProcBuff), Is.Empty, "OnOwnerAttackHit");
            Assert.That(Player.Buffs.EnumerateBuffs(AttackedProcBuff), Is.Empty, "OnAttacked");
            Assert.That(Player.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(10000 - 10), "the damage still lands");
        });
    }

    private void HoldObjectWeapon() {
        var weapon = (ObjectWeapon) RuntimeHelpers.GetUninitializedObject(typeof(ObjectWeapon));
        test.Session.HeldLiftup = new LiftupWeapon(weapon, 0, 0, 1);
        test.TakeSent();
    }

    [Test]
    public void AHit_LetsGoOfTheHeldObjectWeapon() {
        HoldObjectWeapon();
        Hit(eventDisable: false);
        Assert.Multiple(() => {
            Assert.That(test.Session.HeldLiftup, Is.Null);
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.ResponseCube), "the drop goes to the field");
        });
    }

    [Test]
    public void AHitWithReleaseObjectWeaponOnHit0_KeepsTheHeldObjectWeapon() {
        HoldObjectWeapon();
        Hit(eventDisable: false, keepObjectWeapon: true);
        Assert.Multiple(() => {
            Assert.That(test.Session.HeldLiftup, Is.Not.Null);
            Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.ResponseCube));
        });
    }
}
