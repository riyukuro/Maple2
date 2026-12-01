using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// An npc's hit on a player, the whole damage formula: Rate x pap x (1500 - par) / 1500 / defense x the npc factor,
// spread over its top 4 %. The examples are npcs of the KR and NA npc tables against knights of their level (defense and
// physical resistance of userStat), the npc's attack after its npcStatFactorByPlayerCount rate.
public class NpcHitTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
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
        Assert.That(pierced, Is.EqualTo(plain * factor).Within(2));
    }

    [Test]
    public void PiercingPartOfDefense() {
        Assert.That(DamageCalculator.DefensePierce(0, 0), Is.EqualTo(1));
        Assert.That(DamageCalculator.DefensePierce(0.15, 0), Is.EqualTo(0.85).Within(1e-9));
        Assert.That(DamageCalculator.DefensePierce(0.3, 0), Is.EqualTo(0.7).Within(1e-9));
        Assert.That(DamageCalculator.DefensePierce(0.6, 0), Is.EqualTo(0.7).Within(1e-9));
        // The target's piercing resistance divides the rate: 30 % against 100 % resistance counts 85 % of the defense.
        Assert.That(DamageCalculator.DefensePierce(0.3, 1), Is.EqualTo(0.85).Within(1e-9));
    }
}
