using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using System.Numerics;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Util;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// The premium dungeon's battle rides (Thunder 99910090, Alon 99910100, Oscar 99910110; maps 2000385 and 2000393): their
// six skills are rate 0 with a value only and the rides have weapon attack 0, so the plain formula hit a statue of
// 50000 health for 2 to 10. On these rides, on the dungeon's maps, those skills hit the dungeon's statues (29000144,
// 29000147, 29000148, 29000149) for 2.5 times the KMS2 client's value (three times the server's) as a percentage of
// their maximum health (DamageCalculator.PremiumDungeonRideDamage). Every other target, map, caster, ride and value
// skill, the Iron Hog's constant hits and the dungeon skills off these rides keep their damage.
public class PremiumDungeonRideTests : NpcHitFixture {
    private const long StatueHealth = 50_000;

    // Every other skill of the KR data with a value that is not a constant (skill, value of a level): object weapons,
    // item skills, field traps, the max-health skills and the rest of the census.
    private static readonly long[] CensusValues = [
        19900021, 1, 40356022, 1, 40356023, 1, 40356024, 1, 40356025, 1, 40356032, 1, 40356033, 1, 40356034, 1,
        40356035, 1, 40442007, 1, 40442008, 1, 40501026, 1, 40501027, 1, 40600091, 1, 40600092, 1, 49190002, 1,
        49190003, 1, 49190004, 1, 49190005, 1, 49190012, 1, 49190022, 1, 49286002, 1, 49286012, 1, 60170011, 80,
        60170031, 60, 60170041, 60, 70000023, 1, 70000040, 1, 70000056, 1, 70000064, 1, 70000065, 28831, 70000071, 1,
        70000093, 1, 70000095, 1, 70000096, 999, 70000102, 1, 70000115, 1, 70000118, 1, 81000081, 1, 90300011, 1,
        90300012, 1, 90900001, 1, 90900002, 1, 90900003, 1, 90900004, 1, 90900005, 1, 90900006, 1, 90900007, 1,
        90900008, 1, 90900009, 1, 90900010, 1, 90900011, 1, 90900012, 1, 90900013, 1, 90900014, 1, 90900015, 1,
        90900016, 1, 90900018, 1, 90900020, 1, 90900022, 1, 90900024, 1, 90900026, 1, 90900028, 1, 90900030, 1,
        90900032, 1, 90900034, 1, 90900036, 1, 90900040, 1, 90900042, 1, 90900044, 1, 90900046, 1, 90900048, 1,
        90900052, 1, 90900056, 1, 90900058, 1, 90900060, 1, 90900062, 1, 90900064, 1, 90900066, 1, 90900068, 1,
        90900070, 1, 90900072, 1, 90900074, 1, 90900076, 1, 90900078, 1, 90900080, 1, 90900082, 1, 90900084, 1,
        90900086, 1, 90900088, 1, 90900090, 1, 90900092, 1, 90900094, 1, 90900096, 1, 90900098, 1, 90900100, 1,
        90900102, 1, 90900104, 1, 90900105, 1, 90900106, 1, 92000101, 255, 92000102, 255, 92000103, 255,
        92001005, 204, 92001005, 408, 92001005, 755, 92001013, 301, 92001013, 600, 92001013, 1111, 92001018, 271,
        92001018, 541, 92001018, 1001, 92001022, 557, 92001022, 1114, 92001022, 2061, 92001030, 115, 92001030, 230,
        92001030, 425, 92001031, 115, 92001031, 230, 92001031, 425, 92001040, 151, 92001040, 300, 92001040, 556,
        92002017, 650, 92002022, 65, 92002022, 250, 92002022, 450, 92003003, 250, 92003003, 460, 92003003, 851,
        92003009, 510, 92003009, 656, 92003009, 1212, 92003018, 610, 92003018, 1030, 92003018, 1906, 92003021, 730,
        92003021, 1240, 92003021, 2294, 92003025, 320, 92003025, 544, 92003025, 1007, 92004008, 239, 92004008, 477,
        92004008, 883, 92004021, 336, 92004021, 671, 92004021, 1242, 92004028, 336, 92004028, 671, 92004028, 1242,
        92005005, 298, 92005005, 597, 92005005, 1104, 92005010, 119, 92005021, 199, 92005021, 398, 92005021, 737,
        92005022, 215, 92005022, 429, 92005022, 794, 92005028, 1694, 92005028, 3388, 92005028, 6268, 92006014, 504,
        92006014, 1008, 92006014, 1865, 92006015, 216, 92006015, 432, 92006015, 799, 92006025, 1584, 92006025, 3168,
        92006025, 5861, 92007008, 901, 92007008, 1632, 92007008, 2968, 92007010, 1162, 92007010, 2101,
        92007010, 3925, 92007017, 550, 92007025, 1000, 92007025, 1782, 92007025, 3264, 92007035, 850, 92007035, 1504,
        92007035, 2783, 92008013, 313, 92008013, 563, 92008013, 937, 92008017, 300, 92008017, 540, 92008017, 860,
        92009019, 670, 92009019, 1341, 92009019, 2481, 92009034, 435, 92009034, 872, 92009034, 1612, 92010017, 55,
        92010017, 99, 92010017, 163, 92011007, 226, 92011007, 453, 92011007, 838, 92011019, 196, 92011019, 393,
        92011019, 726
    ];

    private static IEnumerable<TestCaseData> Census() {
        for (int i = 0; i < CensusValues.Length; i += 2) {
            yield return new TestCaseData((int) CensusValues[i], CensusValues[i + 1]).SetName($"Census_{CensusValues[i]}_{CensusValues[i + 1]}");
        }
    }

    // A statue of the dungeon (29000144 unless given: 50000 health, no defense) on map 2000393 (or the map given) and the
    // player with a ride's neutral stats.
    private (FieldNpc Statue, FieldPlayer Player) Setup(int npcId = 29000144, int map = 2000393, int friendly = 0, int npcClass = 1) {
        FieldNpc template = Spawn(0);
        typeof(FieldManager).GetField("<MapId>k__BackingField", Any)!.SetValue(Field, map);
        NpcMetadata metadata = template.Value.Metadata with {
            Id = npcId, Basic = template.Value.Metadata.Basic with { Friendly = friendly, Class = npcClass },
        };
        FieldNpc? statue = Field.SpawnNpc(metadata, new Vector3(150, 0, 0), Vector3.Zero);
        Assert.That(statue, Is.Not.Null);
        Set(statue!.Stats.Values, BasicAttribute.Health, StatueHealth);
        Set(statue.Stats.Values, BasicAttribute.Defense, 0);
        Set(statue.Stats.Values, BasicAttribute.Evasion, 0);
        FieldPlayer player = test.Session.Player;
        player.Stats.ResetActor(player);
        test.Session.Ride = new RideManager(test.Session);
        Set(player.Stats.Values, BasicAttribute.MinWeaponAtk, 0);
        Set(player.Stats.Values, BasicAttribute.MaxWeaponAtk, 0);
        Set(player.Stats.Values, BasicAttribute.BonusAtk, 0);
        Set(player.Stats.Values, BasicAttribute.PetBonusAtk, 0);
        Set(player.Stats.Values, BasicAttribute.PhysicalAtk, 1);
        Set(player.Stats.Values, BasicAttribute.MagicalAtk, 1);
        Set(player.Stats.Values, BasicAttribute.Accuracy, 1000);
        return (statue, player);
    }

    // Puts the player on a battle ride of the riding data's stats (the premium rides: weapon and bonus attack 0).
    private void Mount(int rideId, long maxWeaponAttack = 0, long physicalAttack = 1, int? ownerId = null,
        bool noStatLines = false) {
        var stats = new Dictionary<BasicAttribute, long> {
            [BasicAttribute.MinWeaponAtk] = 0, [BasicAttribute.MaxWeaponAtk] = maxWeaponAttack, [BasicAttribute.BonusAtk] = 0,
            [BasicAttribute.PhysicalAtk] = physicalAttack, [BasicAttribute.MagicalAtk] = 1,
        };
        var metadata = new RideMetadata(rideId, "", new RideMetadataBasic(RideOnType.Battle, 0, 0, 0, false, 0, 0),
            new RideMetadataSpeed(1, 1, 1, 1), noStatLines ? new Dictionary<BasicAttribute, long>() : stats);
        test.Session.Ride.Ride = new Ride(ownerId ?? test.Session.Player.ObjectId, metadata, new RideOnActionBattle(rideId, 1, rideId, 1));
    }

    private static SkillMetadataDamage Damage(long value, float rate = 0, bool constant = false) =>
        new(Count: 1, Rate: rate, HitSpeed: 0, HitDelay: 0, IsConstDamage: constant, Value: value, DamageByTargetMaxHp: 0,
            SuperArmorBreak: true, Push: null);

    // One hit of the skill's attack on the statue, its health full again first.
    private static (DamageType Type, long Amount) Hit(FieldPlayer player, FieldNpc statue, int skillId, long value,
        float rate = 0, bool constant = false) {
        Stat health = statue.Stats.Values[BasicAttribute.Health];
        health.Add(health.Total - health.Current);
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with {
            AttackType = AttackType.Physical,
        };
        var skill = new SkillMetadata(skillId, 1, null, property, null!, null!);
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = Damage(value, rate, constant),
        };
        var record = new DamageRecord(skill, attack) { SkillId = skillId };
        statue.ApplyDamage(player, record, attack);
        return record.Targets[statue.ObjectId].Damage.Single();
    }

    // The six skills on their own rides with the server's values: 2.5 times the client's value as a percentage of 50000.
    [TestCase(99910090, 99910091, 8, 30_000)] // Thunder: 24 x 2.5 = 60 %
    [TestCase(99910090, 99910092, 10, 37_500)] // Thunder: 30 x 2.5 = 75 %
    [TestCase(99910100, 99910101, 2, 7_500)] // Alon: 6 x 2.5 = 15 % on each of its two hits
    [TestCase(99910100, 99910102, 8, 30_000)] // Alon: 24 x 2.5 = 60 %
    [TestCase(99910110, 99910111, 2, 7_500)] // Oscar: 6 x 2.5 = 15 %
    [TestCase(99910110, 99910112, 5, 18_750)] // Oscar: 15 x 2.5 = 37.5 %
    public void APremiumRideSkillHitsAStatueForAShareOfItsMaxHealth(int ride, int skill, long value, long hit) {
        (FieldNpc statue, FieldPlayer player) = Setup();
        Mount(ride);
        Assert.That(Hit(player, statue, skill, value), Is.EqualTo((DamageType.Normal, hit)));
    }

    // Every round's statue (10 s, 8 s, 6 s and 4.5 s before its AI removes it) on both dungeon maps.
    [TestCase(29000144, 2000393)]
    [TestCase(29000147, 2000393)]
    [TestCase(29000148, 2000393)]
    [TestCase(29000149, 2000393)]
    [TestCase(29000149, 2000385)]
    public void EveryStatueOfBothMapsTakesTheShare(int npcId, int map) {
        (FieldNpc statue, FieldPlayer player) = Setup(npcId, map);
        Mount(99910090);
        Assert.That(Hit(player, statue, 99910092, 10), Is.EqualTo((DamageType.Normal, 37_500L)));
    }

    // The share is taken in double: 75 % of 50,000,000 is 37,500,000, and 30 % (a float) is 15,000,000; a long times a
    // float gave 15,000,001.
    [Test]
    public void AShareOfALargeHealthIsExact() {
        (FieldNpc statue, FieldPlayer player) = Setup();
        Set(statue.Stats.Values, BasicAttribute.Health, 50_000_000);
        Mount(99910090);
        Assert.Multiple(() => {
            Assert.That(Hit(player, statue, 99910092, 10).Amount, Is.EqualTo(37_500_000));
            Assert.That(DamageCalculator.TargetMaxHpDamage(player, statue, 0.3f), Is.EqualTo(15_000_000));
        });
    }

    // A boss (class 4 or 6) or friendly npc of a statue's id, another npc, a statue on another map: the value itself.
    [TestCase(29000144, 2000393, 0, 4, TestName = "ABossKeepsTheValue_Class4")]
    [TestCase(29000144, 2000393, 0, 6, TestName = "ABossKeepsTheValue_Class6")]
    [TestCase(29000144, 2000393, 2, 1, TestName = "AFriendlyNpcKeepsTheValue")]
    [TestCase(21000041, 2000393, 0, 1, TestName = "AnotherNpcKeepsTheValue")]
    [TestCase(29000144, 2000023, 0, 1, TestName = "AStatueOnAnotherMapKeepsTheValue")]
    public void OtherTargetsAndMapsKeepTheValue(int npcId, int map, int friendly, int npcClass) {
        (FieldNpc target, FieldPlayer player) = Setup(npcId, map, friendly, npcClass);
        Mount(99910090);
        Assert.That(Hit(player, target, 99910092, 10), Is.EqualTo((DamageType.Normal, 10L)));
    }

    // A player target, an npc caster, the ride of another of the six skills, a passenger (not the ride's owner), a rate
    // above 0: the rule does not apply.
    [Test]
    public void OtherCastersRidesAndRatesDoNotTakeTheShare() {
        (FieldNpc statue, FieldPlayer player) = Setup();
        Mount(99910090);
        Assert.Multiple(() => {
            Assert.That(DamageCalculator.PremiumDungeonRideDamage(player, player, 99910092, Damage(10)), Is.Null, "a player target");
            Assert.That(DamageCalculator.PremiumDungeonRideDamage(statue, statue, 99910092, Damage(10)), Is.Null, "an npc caster");
            Assert.That(DamageCalculator.PremiumDungeonRideDamage(player, statue, 99910092, Damage(10, rate: 1)), Is.Null, "rate 1");
            Assert.That(DamageCalculator.PremiumDungeonRideDamage(player, statue, 99910092, Damage(10)), Is.EqualTo(37_500), "the rule");
            Assert.That(Hit(player, statue, 99910101, 2).Amount, Is.EqualTo(2), "Alon's skill on Thunder");
            Mount(99910090, ownerId: player.ObjectId + 1);
            Assert.That(Hit(player, statue, 99910092, 10).Amount, Is.EqualTo(10), "a passenger");
        });
    }

    // Off the ride (all six skills, and after a dismount), on another battle ride (99910350: physical attack 100) or on a
    // ride with a weapon attack, the same skills keep the plain formula: the value itself.
    [Test]
    public void TheSameSkillsElsewhereKeepTheirValue() {
        (FieldNpc statue, FieldPlayer player) = Setup();
        (int Skill, long Value)[] skills = [(99910091, 8), (99910092, 10), (99910101, 2), (99910102, 8), (99910111, 2), (99910112, 5)];
        Assert.Multiple(() => {
            foreach ((int skill, long value) in skills) {
                Assert.That(Hit(player, statue, skill, value).Amount, Is.EqualTo(value), $"{skill} on foot");
            }
            // A ride of no stat lines (no weapon or bonus attack either), so the dismount rebuilds no stats.
            Mount(99910100, noStatLines: true);
            Assert.That(Hit(player, statue, 99910101, 2).Amount, Is.EqualTo(7_500), "on the ride");
            test.Session.Ride.Dismount(RideOffType.AdditionalEffect);
            Assert.That(test.Session.Ride.Ride, Is.Null);
            Assert.That(Hit(player, statue, 99910101, 2).Amount, Is.EqualTo(2), "after the dismount");
            Mount(99910350, physicalAttack: 100);
            Assert.That(Hit(player, statue, 99910101, 2).Amount, Is.EqualTo(2), "on 99910350");
            Mount(99910100, maxWeaponAttack: 10);
            Assert.That(Hit(player, statue, 99910101, 2).Amount, Is.Not.EqualTo(7_500), "a premium ride id with a weapon attack");
            Mount(99910100);
            Assert.That(Hit(player, statue, 99910101, 2, constant: true).Amount, Is.EqualTo(2), "a constant value");
        });
    }

    // The Iron Hog's constant hits (99910001, 99910002 on its ride 99910000) and 99910351 (no damage) do not change, on
    // their own ride or on a premium ride.
    [TestCase(99910000)]
    [TestCase(99910100)]
    public void IronHogAndTheNoDamageSkillKeepTheirHits(int ride) {
        (FieldNpc statue, FieldPlayer player) = Setup();
        Mount(ride);
        Assert.Multiple(() => {
            Assert.That(Hit(player, statue, 99910001, 1803, constant: true), Is.EqualTo((DamageType.Normal, 1803L)));
            Assert.That(Hit(player, statue, 99910002, 4207, constant: true), Is.EqualTo((DamageType.Normal, 4207L)));
            Assert.That(Hit(player, statue, 99910351, 0).Amount, Is.EqualTo(0));
        });
    }

    // Every other value skill hits the same on a premium ride as on foot: the value itself.
    [TestCaseSource(nameof(Census))]
    public void EveryOtherValueSkillKeepsItsHitOnAPremiumRide(int skill, long value) {
        (FieldNpc statue, FieldPlayer player) = Setup();
        long onFoot = Hit(player, statue, skill, value).Amount;
        Mount(99910100);
        long riding = Hit(player, statue, skill, value).Amount;
        Assert.Multiple(() => {
            Assert.That(onFoot, Is.EqualTo(value));
            Assert.That(riding, Is.EqualTo(onFoot));
        });
    }
}
