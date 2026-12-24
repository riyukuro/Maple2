using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// How often and when a splash region fires (FieldSkill, SplashTiming), on rows of the data and with the field's updates
// 15 ms apart. The times are those of GMS2 packets.
public class RegionFireCountTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long Placed = 1_000;
    internal const int UpdateMs = 15;

    internal static SkillEffectMetadataSplash Splash(int interval, int delay, bool immediate) => new(Interval: interval, Delay: delay, RemoveDelay: 0,
        UseDirection: false, ImmediateActive: immediate, NonTargetActive: false, OnlySensingActive: false, DependOnCasterState: false, Independent: false, Chain: null);

    private static SkillMetadata Skill() {
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, false), [], new Dictionary<string, byte>())],
            OnlyManualActiveSplash = false,
        };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(10500222, 1, null, property, null!, level);
    }

    // The fires of a region of the row, each in ms after it is placed. The field does not update from late to late + lateMs.
    internal static List<long> Fires(TestGameSession test, SkillEffectMetadataSplash splash, int fireCount, long late = long.MaxValue, long lateMs = 0) {
        FieldManager field = test.Session.Field!;
        void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, tick);
        SetTick(Placed);
        // The caster stays in the skill state: a row with dependOnCasterState ends when it leaves.
        test.Session.Player.CastTaken();
        var region = new FieldSkill(field, 905, test.Session.Player, Skill(), fireCount, splash, Vector3.Zero) { Position = Vector3.Zero };
        var fires = new List<long>();
        long after = 0;
        // An update either fires or goes to the next fire: a region that does neither would run for ever.
        int updates = 0;
        while (region.FireCount > 0) {
            Assert.That(++updates, Is.LessThanOrEqualTo(2 * fireCount + 10), $"the region stopped firing with {region.FireCount} fires left");
            SetTick(Placed + after);
            int left = region.FireCount;
            region.Update(Placed + after);
            if (region.FireCount < left) {
                fires.Add(after);
            }
            // The updates before the next fire do nothing.
            long steps = Math.Max(1, (region.NextTick - Placed - after + UpdateMs - 1) / UpdateMs);
            after += region.FireCount > 0 ? steps * UpdateMs : 0;
            if (after >= late) {
                after += lateMs;
                late = long.MaxValue;
            }
        }
        return fires;
    }

    private static TestGameSession Session() {
        var test = new TestGameSession();
        test.Start();
        return test;
    }

    private static void AreAt(List<long> fires, params long[] times) {
        Assert.That(fires, Has.Count.EqualTo(times.Length));
        Assert.That(fires.Zip(times, (fire, time) => fire - time), Is.All.InRange(0, UpdateMs), string.Join(", ", fires));
    }

    // 10500222, placed by 10500221: delay 800, interval 0, 15 fires; the skill's text says 15 times.
    [Test]
    public void ARowWithoutAnIntervalFiresItsWholeCountAStepApart() {
        AreAt(Fires(Session(), Splash(0, 800, false), 15), Enumerable.Range(0, 15).Select(i => 800L + i * 100).ToArray());
    }

    // 10500244, placed by 10500243: immediateActive, interval 0, 5 fires; the skill's text says 5 times.
    [Test]
    public void AnImmediateRowWithoutAnIntervalFiresTwiceAtOnce() {
        AreAt(Fires(Session(), Splash(0, 0, true), 5), 0, 0, 100, 200, 300);
    }

    // One fire stays one: 3,556 KR rows have interval 0 and fireCount 1.
    [Test]
    public void ARowOfOneFireFiresOnce() {
        AreAt(Fires(Session(), Splash(0, 0, true), 1), 0);
        AreAt(Fires(Session(), Splash(0, 1_500, false), 1), 1_500);
    }

    // An interval counts in whole steps of 100 ms: 10900154 (75, 14 fires), 10900156 (150, 7 fires), 99910195 (250 after
    // a delay of 750, 8 fires).
    [Test]
    public void AnIntervalGoesUpToTheNextStep() {
        AreAt(Fires(Session(), Splash(75, 0, true), 14), Enumerable.Range(0, 14).Select(i => i * 100L).ToArray());
        AreAt(Fires(Session(), Splash(150, 0, true), 7), Enumerable.Range(0, 7).Select(i => i * 200L).ToArray());
        AreAt(Fires(Session(), Splash(250, 750, false), 8), Enumerable.Range(0, 8).Select(i => 1_000L + i * 300).ToArray());
        AreAt(Fires(Session(), Splash(500, 0, true), 6), 0, 500, 1_000, 1_500, 2_000, 2_500);
    }

    // 99999763, placed by 60300104: delay 2147483647, interval 1000, 23 fires.
    [Test]
    public void ADelayPastTheLargestIntIsNone() {
        AreAt(Fires(Session(), Splash(1_000, int.MaxValue, false), 23), Enumerable.Range(0, 23).Select(i => i * 1_000L).ToArray());
    }

    // A field update that comes late takes no fire from a region of a few: the next follows an interval after it.
    [Test]
    public void AHitchOfTheServerTakesNoFire() {
        List<long> fires = Fires(Session(), Splash(0, 800, false), 15, late: 1_000, lateMs: 450);
        Assert.Multiple(() => {
            Assert.That(fires, Has.Count.EqualTo(15));
            Assert.That(fires.Zip(fires.Skip(1), (a, b) => b - a).Min(), Is.GreaterThanOrEqualTo(100 - UpdateMs), "never bunched");
        });
    }
}
