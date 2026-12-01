using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// A region that fires only once something enters it (onlySensingActive): it looks from the moment it is placed and
// on every field update after, a look that finds no one takes none of its fires, and its life (delay, its fires'
// intervals and removeDelay) ends it. Its rows give the life in delay (a pet snare's 93000002, delay 30000) or in
// interval (Med Kit 10600092, interval 30000; Booby Trap 10600292, interval 20000).
public class SensingRegionTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    // A level with no attack: no look finds anyone.
    private static SkillMetadata Skill() {
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, false), [], new Dictionary<string, byte>())],
            OnlyManualActiveSplash = false,
        };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(93000002, 1, null, property, null!, level);
    }

    private static void SetTick(FieldManager field, long tick) {
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, tick);
    }

    private static FieldSkill Place(TestGameSession test, int delay, int interval, int fireCount = 1) {
        FieldManager field = test.Session.Field!;
        SetTick(field, 1_000);
        var splash = new SkillEffectMetadataSplash(Interval: interval, Delay: delay, RemoveDelay: 0, UseDirection: true,
            ImmediateActive: false, NonTargetActive: false, OnlySensingActive: true, DependOnCasterState: false, Independent: false, Chain: null);
        return new FieldSkill(field, 905, test.Session.Player, Skill(), fireCount, splash, Vector3.Zero) { Position = Vector3.Zero };
    }

    [TestCase(30_000, 0, 31_000)] // 93000002: its life in delay
    [TestCase(30_000, 500, 31_500)]
    [TestCase(0, 30_000, 31_000)] // 10600092: its life in interval
    [TestCase(0, 20_000, 21_000)] // 10600292
    [TestCase(1_500, 10_000, 12_500)] // 44110061
    public void EmptyLooksKeepTheRegionWaiting(int delay, int interval, long end) {
        var test = new TestGameSession();
        test.Start();
        FieldManager field = test.Session.Field!;
        FieldSkill region = Place(test, delay, interval);
        Assert.That(region.Active, Is.False);
        Assert.That(region.NextTick, Is.EqualTo(1_000), "looks from the moment it is placed");

        foreach (long tick in new[] { 1_000L, 1_050, 1_100, 6_000, end - 50, end }) {
            SetTick(field, tick);
            region.Update(tick);
            Assert.Multiple(() => {
                Assert.That(region.Active, Is.False, $"no one found at {tick}");
                Assert.That(region.FireCount, Is.EqualTo(1), $"no fire taken at {tick}");
                Assert.That(region.NextTick, Is.EqualTo(tick + 1), $"looks again on the next update after {tick}");
                Assert.That(region.Enabled, Is.True, $"alive at {tick}");
            });
        }

        SetTick(field, end + 1);
        region.Update(end + 1);
        Assert.Multiple(() => {
            Assert.That(region.FireCount, Is.EqualTo(0));
            Assert.That(region.NextTick, Is.EqualTo(long.MaxValue));
            Assert.That(region.Enabled, Is.False, $"past its life at {end + 1}");
        });
    }

    // Mesla Coil 10600262 (interval 500, fireCount 30): its life spans its fires.
    [Test]
    public void ARegionOfSeveralFiresLooksForAllOfThem() {
        var test = new TestGameSession();
        test.Start();
        FieldManager field = test.Session.Field!;
        FieldSkill region = Place(test, 0, 500, 30);
        Assert.That(region.FireCount, Is.EqualTo(30));
        SetTick(field, 15_000);
        region.Update(15_000);
        Assert.That(region.Enabled, Is.True, "looking at 14 s");
        SetTick(field, 16_001);
        region.Update(16_001);
        Assert.That(region.Enabled, Is.False, "past 15 s");
    }

    // A region of several fires found late in its life fires only until its life ends: Mesla Coil 10600262
    // (interval 500, fireCount 30, a 15 s life) found at 14 s fires at 14, 14.5 and 15 s and is then gone, not left
    // firing its other 27 fires for 13.5 s more.
    [Test]
    public void ARegionFoundLateFiresOnlyUntilItsLifeEnds() {
        var test = new TestGameSession();
        test.Start();
        FieldManager field = test.Session.Field!;
        FieldSkill region = Place(test, 0, 500, 30);
        // Found at 14 s (the look itself needs an attack and a target; Update takes it from here as found).
        typeof(FieldSkill).GetField("<Active>k__BackingField", Any)!.SetValue(region, true);
        typeof(FieldSkill).GetProperty(nameof(FieldSkill.NextTick))!.SetValue(region, 15_000L);
        foreach (long tick in new[] { 15_000L, 15_500, 16_000 }) {
            SetTick(field, tick);
            region.Update(tick);
            Assert.That(region.Enabled, Is.True, $"firing at {tick}");
        }
        Assert.That(region.FireCount, Is.EqualTo(27), "three fires taken");

        SetTick(field, 16_500);
        region.Update(16_500);
        Assert.Multiple(() => {
            Assert.That(region.FireCount, Is.EqualTo(0), "no fire past its life");
            Assert.That(region.Enabled, Is.False, "gone past its 15 s life");
        });
    }

    // A row without fireCount (-1 from the field) fires once.
    [Test]
    public void ARowWithoutFireCountFiresOnce() {
        var test = new TestGameSession();
        test.Start();
        Assert.That(Place(test, 0, 30_000, -1).FireCount, Is.EqualTo(1));
    }
}
