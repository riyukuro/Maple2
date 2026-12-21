using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A field with one npc of the given attacks and the test player as its target: the harness of the npc hit tests.
public abstract class NpcHitFixture : TriggerTestBase {
    protected const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int NpcId = 21000041;

    private static NpcMetadata Npc(long pap, long map) {
        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 1, false, 0, 0, 0, 0, [], [], 0);
        var stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> {
            [BasicAttribute.Health] = 1_000_000,
            [BasicAttribute.PhysicalAtk] = pap,
            [BasicAttribute.MagicalAtk] = map,
        }, [], [], [], []);
        return new NpcMetadata(NpcId, "npc", "", new NpcMetadataModel("test_model", 1, 1), stat, basic,
            new NpcMetadataDistance(0, 0, 0, 0, 0, 0, 0), new NpcMetadataSkill([], 0),
            new NpcMetadataProperty([], new NpcMetadataCapsule(10, 100), null),
            new NpcMetadataDropInfo(0, 0, [], [], [], [], []), new NpcMetadataAction(0, 100, 100, [], 0, ""),
            new NpcMetadataDead(0, 0, 0, 0, 0), null, new NpcMetadataLookAtTarget("", false, false));
    }

    internal FieldNpc Spawn(long pap, long map = 0) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int,
            IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        NpcMetadata metadata = Npc(pap, map);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, TriggerNpcSpawnTests.NpcTable(metadata));
        FieldNpc? npc = Field.SpawnNpc(metadata, new Vector3(100, 0, 0), Vector3.Zero);
        Assert.That(npc, Is.Not.Null);
        test.TakeSent();
        return npc!;
    }

    internal static void Set(Stats stats, BasicAttribute attribute, long value) {
        stats[attribute].AddTotal(value - stats[attribute].Total);
    }

    // The target: a player with only the defense and resistances given.
    internal FieldPlayer Knight(long defense, long physicalRes, long magicalRes = 0) {
        FieldPlayer player = test.Session.Player;
        Set(player.Stats.Values, BasicAttribute.Defense, defense);
        Set(player.Stats.Values, BasicAttribute.PhysicalRes, physicalRes);
        Set(player.Stats.Values, BasicAttribute.MagicalRes, magicalRes);
        return player;
    }

    internal static DamagePropertyRecord Attack(float rate, AttackType type = AttackType.Physical) => new() {
        CanCrit = false, AttackType = type, Rate = rate, SuperArmorBreak = true,
    };

    // The lowest and highest of many hits.
    internal static (long Min, long Max) Hits(IActor caster, IActor target, DamagePropertyRecord property, int count = 400) {
        long min = long.MaxValue, max = long.MinValue;
        for (int i = 0; i < count; i++) {
            (DamageType type, long hit) = DamageCalculator.CalculateDamage(caster, target, property);
            Assert.That(type, Is.EqualTo(DamageType.Normal));
            min = Math.Min(min, hit);
            max = Math.Max(max, hit);
        }
        return (min, max);
    }
}

// An npc's hit on a player, the whole damage formula: Rate x pap x (1500 - par) / 1500 / defense x the npc factor,
// spread over its top 4 %. The examples are npcs of the KR and NA npc tables against knights of their level (defense and
// physical resistance of userStat), the npc's attack after its npcStatFactorByPlayerCount rate.
public class NpcHitTests : NpcHitFixture {
    // npc, pap (after its player count rate), skill rate, the knight's defense and physical resistance, the hit range.
    [TestCase(21000041, 182, 0.5f, 60, 10, 2, 2)] // Stump, skill 40038001, Lv 10 knight
    [TestCase(23000011, 769_098, 1f, 1500, 150, 631, 657)] // Pyrros Fard, KR table, skill 50100781, Lv 50 knight
    [TestCase(23000011, 419_962, 1f, 1500, 150, 344, 359)] // Pyrros Fard, NA table (pap + hiddenwapadd03)
    [TestCase(21420101, 826_585, 1f, 3000, 300, 301, 314)] // Piris, KR table x 0.7, skill 40501001, Lv 60 knight
    [TestCase(21420101, 1_281_851, 1f, 3000, 300, 467, 487)] // Piris, NA table (pap + hiddenwapadd03) x 0.7
    public void WorkedExamples(int npcId, long pap, float rate, long defense, long par, long min, long max) {
        FieldNpc npc = Spawn(pap);
        FieldPlayer knight = Knight(defense, par);
        (long low, long high) = Hits(npc, knight, Attack(rate));
        Assert.That(low, Is.GreaterThanOrEqualTo(min), $"npc {npcId}");
        Assert.That(high, Is.LessThanOrEqualTo(max), $"npc {npcId}");
        Assert.That(high, Is.GreaterThanOrEqualTo(max - 1), $"npc {npcId}");
    }

    // Piercing is a rate (thousandths): 15 % counts 85 % of the defense, so the hit is 1 / 0.85 of the plain one; 30 % is
    // the cap. Before, the stat was taken as 1 + rate, so no piercing halved every hit and 15 % gave 1.08 of the plain hit.
    [TestCase(150, 1 / 0.85)]
    [TestCase(300, 1 / 0.7)]
    [TestCase(500, 1 / 0.7)]
    public void PiercingCountsLessOfTheDefense(long piercing, double factor) {
        FieldNpc npc = Spawn(1_000_000);
        FieldPlayer knight = Knight(1000, 0);
        (_, long plain) = Hits(npc, knight, Attack(1));
        Set(npc.Stats.Values, BasicAttribute.Piercing, piercing);
        (_, long pierced) = Hits(npc, knight, Attack(1));
        // Each side is the highest of 400 rolls over a spread of about 57 values, and now and then one misses the top
        // value by 1; that is a difference of up to the factor (1.43) plus the rounding, so 3 is the tolerance.
        Assert.That(pierced, Is.EqualTo(plain * factor).Within(3));
    }

    [Test]
    public void PiercingPartOfDefense() {
        Assert.That(DamageCalculator.DefensePierce(0, 0), Is.EqualTo(1));
        Assert.That(DamageCalculator.DefensePierce(0.15, 0), Is.EqualTo(0.85).Within(1e-9));
        Assert.That(DamageCalculator.DefensePierce(0.3, 0), Is.EqualTo(0.7).Within(1e-9));
        Assert.That(DamageCalculator.DefensePierce(0.6, 0), Is.EqualTo(0.7).Within(1e-9));
        // The target's piercing resistance divides the rate: 30 % against 100 % resistance counts 85 % of the defense.
        Assert.That(DamageCalculator.DefensePierce(0.3, 1), Is.EqualTo(0.85).Within(1e-9));
        // A resistance of -1 (90000806's last level) or below: no piercing still counts the whole defense (0 / 0 gave
        // NaN, a hit of no number), and any piercing the cap (a negative share would raise the defense).
        Assert.That(DamageCalculator.DefensePierce(0, -1), Is.EqualTo(1));
        Assert.That(DamageCalculator.DefensePierce(0, -1.5), Is.EqualTo(1));
        Assert.That(DamageCalculator.DefensePierce(0.05, -1), Is.EqualTo(0.7).Within(1e-9));
        Assert.That(DamageCalculator.DefensePierce(0.05, -1.5), Is.EqualTo(0.7).Within(1e-9));
        Assert.That(DamageCalculator.DefensePierce(0.05, -0.5), Is.EqualTo(0.9).Within(1e-9));
    }

    // An attack of neither type (attacktype 0) hits with the npc's higher attack, against that type's resistance; it
    // dealt the least hit, 1, before. An attack of both types counts half the higher attack.
    [TestCase(1_000_000, 900_000, AttackType.Physical)]
    [TestCase(900_000, 1_000_000, AttackType.Magic)]
    public void AnAttackOfNeitherTypeHitsWithTheHigherAttack(long pap, long map, AttackType higher) {
        FieldNpc npc = Spawn(pap, map);
        FieldPlayer knight = Knight(1000, 100, 200);
        (long low, long high) = Hits(npc, knight, Attack(1, higher));
        (long noneLow, long noneHigh) = Hits(npc, knight, Attack(1, AttackType.None));
        (_, long bothHigh) = Hits(npc, knight, Attack(1, AttackType.All));
        Assert.That(noneLow, Is.EqualTo(low).Within(high / 25));
        Assert.That(noneHigh, Is.EqualTo(high).Within(1));
        Assert.That(bothHigh, Is.EqualTo(high / 2.0).Within(1));
    }

    // The hit's type is its attack's own (attacktype), not the skill's ui attackType, which only names the type in the
    // tooltip: skill 40501214 of GMS2 is magic by its ui and its damaging attacks are physical. Metadata ingested
    // before the attack's type was read has none: the skill's type then.
    [TestCase(AttackType.Physical, AttackType.Magic, AttackType.Magic)]
    [TestCase(AttackType.Magic, AttackType.None, AttackType.None)]
    [TestCase(AttackType.None, AttackType.Physical, AttackType.Physical)]
    [TestCase(AttackType.Magic, null, AttackType.Magic)]
    public void TheHitTakesItsAttacksType(AttackType skill, AttackType? attack, AttackType hit) {
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with { AttackType = skill };
        var metadata = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 1, HitSpeed: 0, HitDelay: 0, IsConstDamage: false, Value: 0,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null, ConstDamageByTargetHp: 0, ConstDamageByTargetSp: 0),
            AttackType = attack,
        };
        var record = new DamageRecord(new SkillMetadata(40501214, 1, null, property, null!, null!), metadata);
        Assert.That(record.Properties.AttackType, Is.EqualTo(hit));
    }

    // The metadata JSON leaves out values equal to their type's default: an attack of neither type still reads back
    // as one, and one ingested before the type was read as none.
    [Test]
    public void TheAttacksTypeSurvivesTheMetadataJson() {
        var options = (JsonSerializerOptions) typeof(GameStorage).Assembly
            .GetType("Maple2.Database.Extensions.PropertyBuilderExtensions", true)!
            .GetField("Options", BindingFlags.NonPublic | BindingFlags.Static)!
            .GetValue(null)!;
        SkillMetadataAttack RoundTrip(string json) => JsonSerializer.Deserialize<SkillMetadataAttack>(
            JsonSerializer.Serialize(JsonSerializer.Deserialize<SkillMetadataAttack>(json, options)!, options), options)!;
        Assert.Multiple(() => {
            Assert.That(RoundTrip($"{{\"AttackType\":{(int) AttackType.None}}}").AttackType, Is.EqualTo(AttackType.None));
            Assert.That(RoundTrip($"{{\"AttackType\":{(int) AttackType.All}}}").AttackType, Is.EqualTo(AttackType.All));
            Assert.That(RoundTrip("{}").AttackType, Is.Null);
        });
    }

    // A skill's damage value (not a const one) adds a flat amount to the hit: 239 to 1528 by level on the GMS2 item
    // skill 92004008, of rate 0. The hit multiplied it by the caster's weapon attack roll instead, so a player's hit of
    // rate 0 and value 239 dealt the weapon attack x 239.
    // A bonus or weapon attack resistance of -1 or below divided by 0 or a negative: an infinite or negative attack,
    // then a NaN hit (long.MinValue) that broke every shield. A resistance past 1500 let a negative share through.
    [TestCase(-1f, 0f)]
    [TestCase(0f, -1f)]
    [TestCase(-1.5f, -1.5f)]
    public void AResistanceOfMinusOneOrBelowLeavesAFiniteAttack(float bonusResistance, float weaponResistance) {
        FieldNpc npc = Spawn(1);
        FieldPlayer player = Striker(npc);
        (double min, double max) = player.Stats.GetBonusAttack(bonusResistance, weaponResistance);
        Assert.That(double.IsFinite(min) && min >= 0 && double.IsFinite(max) && max >= 0, Is.True, $"{min}, {max}");
        Assert.That(Maple2.Server.Core.Formulas.Damage.CalculateResistance(3000, 0), Is.EqualTo(0));
    }

    [Test]
    public void TheDamageValueAddsToTheHit() {
        FieldNpc npc = Spawn(1);
        FieldPlayer player = Striker(npc);
        static DamagePropertyRecord Flat(float rate, long value) => new() {
            CanCrit = false, AttackType = AttackType.Physical, Rate = rate, Value = value, SuperArmorBreak = true,
        };
        (long rated, _) = Hits(player, npc, Flat(1, 0), 20);
        Assert.Multiple(() => {
            Assert.That(Hits(player, npc, Flat(0, 239), 20), Is.EqualTo((239L, 239L)));
            Assert.That(Hits(player, npc, Flat(1, 239), 20), Is.EqualTo((rated + 239, rated + 239)));
        });
    }

    // A player of weapon attack 1000 (no roll between min and max) and physical attack 100 that never misses the npc,
    // of defense 100 and no resistance.
    private FieldPlayer Striker(FieldNpc npc) {
        FieldPlayer player = Knight(0, 0);
        // The test session's stats start without an actor, which hits with a bonus attack of 1 as an npc does; a field
        // entry gives them the player (FieldManager.SpawnPlayer), as here.
        player.Stats.ResetActor(player);
        Set(player.Stats.Values, BasicAttribute.MinWeaponAtk, 1000);
        Set(player.Stats.Values, BasicAttribute.MaxWeaponAtk, 1000);
        Set(player.Stats.Values, BasicAttribute.BonusAtk, 0);
        Set(player.Stats.Values, BasicAttribute.PetBonusAtk, 0);
        Set(player.Stats.Values, BasicAttribute.PhysicalAtk, 100);
        Set(player.Stats.Values, BasicAttribute.Accuracy, 1000);
        Assert.That(player.Stats.GetBonusAttack(0, 0), Is.EqualTo((1000.0, 1000.0)));
        Set(npc.Stats.Values, BasicAttribute.Defense, 100);
        Set(npc.Stats.Values, BasicAttribute.PhysicalRes, 0);
        Set(npc.Stats.Values, BasicAttribute.Evasion, 0);
        return player;
    }

    // An attack speed resistance (resAspR) on the target takes that share of the caster's attack speed, a rate of 100
    // at the base, off the hit: the PvP zone buffs 90000798 (0.05 to 0.25) and 90000807 (-0.05 to -0.5). It took the
    // whole attack speed off, so 0.05 at attack speed 100 cut the hit by 500 % and it dealt the least hit, 1.
    [TestCase(0.05f, 0.95)]
    [TestCase(-0.5f, 1.5)]
    public void AnAttackSpeedResistanceTakesItsShareOfTheCastersAttackSpeed(float resistance, double factor) {
        FieldNpc npc = Spawn(1);
        FieldPlayer player = Striker(npc);
        Set(player.Stats.Values, BasicAttribute.AttackSpeed, 100);
        (long plain, _) = Hits(player, npc, Attack(1), 4);
        Assert.That(plain, Is.GreaterThan(100));

        AdditionalEffectMetadata effect = DisabledBuffTests.Effect(90000798);
        effect = effect with {
            Status = effect.Status with { Resistances = new Dictionary<BasicAttribute, float> { [BasicAttribute.AttackSpeed] = resistance } },
        };
        Buff buff = DisabledBuffTests.Held(effect, true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(buff, npc);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(buff, npc);
        var buffs = (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(npc.Buffs)!;
        buffs[effect.Id] = [buff];
        npc.Buffs.EnabledChanged(buff);
        Assert.That(npc.Buffs.GetResistance(BasicAttribute.AttackSpeed), Is.EqualTo(resistance));

        (long low, long high) = Hits(player, npc, Attack(1), 4);
        Assert.That(low, Is.EqualTo(high));
        Assert.That(low, Is.EqualTo(plain * factor).Within(1));
    }

    // Perfect guard (abp, thousandths) blocks the whole hit at its chance: 1000 (a full guard, Berserker buff 10200181)
    // blocks every hit, 0 none. Before, no hit read it and every hit landed.
    [Test]
    public void AFullPerfectGuardBlocksEveryHit() {
        FieldNpc npc = Spawn(1_000_000);
        FieldPlayer knight = Knight(1000, 0);
        Set(knight.Stats.Values, BasicAttribute.PerfectGuard, 1000);
        for (int i = 0; i < 200; i++) {
            Assert.That(DamageCalculator.CalculateDamage(npc, knight, Attack(1)), Is.EqualTo((DamageType.Block, 0L)));
        }
    }

    [Test]
    public void NoPerfectGuardBlocksNoHit() {
        FieldNpc npc = Spawn(1_000_000);
        FieldPlayer knight = Knight(1000, 0);
        Assert.That(knight.Stats.Values[BasicAttribute.PerfectGuard].Total, Is.Zero);
        (long low, _) = Hits(npc, knight, Attack(1), 1000);
        Assert.That(low, Is.GreaterThan(1));
    }

    // A knight shield's 138 (13.8 %): a roll of 0.10 blocks, 0.20 lands, and about 13.8 % of many hits are blocked.
    [Test]
    public void APerfectGuardBlocksItsShareOfTheHits() {
        Assert.That(DamageCalculator.PerfectGuard(138, 0.10), Is.True);
        Assert.That(DamageCalculator.PerfectGuard(138, 0.20), Is.False);
        Assert.That(DamageCalculator.PerfectGuard(0, 0), Is.False);
        Assert.That(DamageCalculator.PerfectGuard(1000, 0.9999), Is.True);

        FieldNpc npc = Spawn(1_000_000);
        FieldPlayer knight = Knight(1000, 0);
        Set(knight.Stats.Values, BasicAttribute.PerfectGuard, 138);
        int blocked = 0;
        const int count = 4000;
        for (int i = 0; i < count; i++) {
            (DamageType type, long hit) = DamageCalculator.CalculateDamage(npc, knight, Attack(1));
            if (type == DamageType.Block) {
                Assert.That(hit, Is.Zero);
                blocked++;
            } else {
                Assert.That(type, Is.EqualTo(DamageType.Normal));
            }
        }
        // 5 standard deviations of 4000 rolls at 13.8 % is about 2.7 %.
        Assert.That(blocked / (double) count, Is.EqualTo(0.138).Within(0.027));
    }
}
