using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// When a region skill leaves the field: a step or two after its last fire. The
// field runs its delayed steps and its regions every 15 ms.
public class RegionEndTests : NpcCastFixture {
    private const int Area = 99999731;
    private static readonly Vector3 Away = new(9000, 9000, 0);
    private const long Placed = 1_000_000;

    private static SkillMetadata AreaSkill(int limit = 0) {
        SkillMetadata skill = Skill(Area, ("Attack_01_A", "p0"));
        return skill with { State = skill.State with { SplashMaxCount = limit } };
    }

    private FieldSkill Place(int fireCount, int interval, int delay = 0, int removeDelay = 0, bool independent = false) {
        HashSet<int> before = Field.DebugFieldSkills.Select(region => region.ObjectId).ToHashSet();
        var splash = new SkillEffectMetadataSplash(Interval: interval, Delay: delay, RemoveDelay: removeDelay, UseDirection: false,
            ImmediateActive: false, NonTargetActive: false, OnlySensingActive: false, DependOnCasterState: false, Independent: independent, Chain: null);
        Field.AddSkill(npc, new SkillEffectMetadata(fireCount, [new SkillEffectMetadata.Skill(Area, 1)], null, splash), [Away]);
        return Field.DebugFieldSkills.Single(region => !before.Contains(region.ObjectId));
    }

    // Runs the field's regions up to the time (in ms after the start) and gives the times of the region damage packets.
    private List<long> RunTo(long until) {
        var fires = new List<long>();
        for (long now = Field.FieldTick - Placed + 15; now <= until; now += 15) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Placed + now);
            Field.Scheduler.InvokeAll();
            foreach (FieldSkill region in Field.DebugFieldSkills) {
                region.Update(Field.FieldTick);
            }
            fires.AddRange(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.SkillDamage && packet[2] == 5).Select(_ => now));
        }
        return fires;
    }

    private bool Stands(FieldSkill region) => Field.DebugFieldSkills.Contains(region);

    // In packets a region goes 0.2 s after its last fire, one with a removeDelay (99999739: 2000) 0.1 s after that time.
    [TestCase(0, 200)]
    [TestCase(1_000, 1_100)]
    [TestCase(2_000, 2_100)]
    public void ARegionStandsAMomentAfterItsLastFire(int removeDelay, int stands) {
        StartCaster(["Idle_A"], AreaSkill());
        FieldSkill region = Place(2, 500, removeDelay: removeDelay);
        List<long> fires = RunTo(1_100);
        Assert.That(fires, Has.Count.EqualTo(2));
        Assert.That(RunTo(fires[1] + stands - 15), Is.Empty);
        Assert.That(Stands(region), Is.True);
        RunTo(fires[1] + stands + 45);
        Assert.That(Stands(region), Is.False);
    }

    // A slow update moves the last fire: the region still stands a moment after it.
    [Test]
    public void ALateLastFireMovesTheEnd() {
        StartCaster(["Idle_A"], AreaSkill());
        FieldSkill region = Place(2, 500);
        RunTo(510);
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Placed + 1_700);
        List<long> fires = RunTo(1_715);
        Assert.That(fires, Has.Count.EqualTo(1));
        RunTo(1_850);
        Assert.That(Stands(region), Is.True);
        RunTo(2_000);
        Assert.That(Stands(region), Is.False);
    }

    // splashMaxCount 2: a region that has fired and only waits to be taken away does not push out one still firing.
    [Test]
    public void ASpentRegionTakesNoPlaceOfTheLimit() {
        StartCaster(["Idle_A"], AreaSkill(limit: 2));
        FieldSkill firing = Place(20, 500);
        FieldSkill spent = Place(1, 0, 100);
        RunTo(150);
        Assert.That(spent.FireCount, Is.Zero);
        Place(20, 500);
        Assert.That(Stands(firing), Is.True);
    }

    // A player who enters is told of a region that waits to be taken away with the tick of its last fire, not with
    // one that never comes: the client plays the area's late effect from that tick on (CRegionSkillObject::PlayLateEffect).
    [Test]
    public void ASpentRegionNamesItsLastFire() {
        StartCaster(["Idle_A"], AreaSkill());
        FieldSkill region = Place(1, 500, removeDelay: 2_000);
        List<long> fires = RunTo(600);
        Assert.That(region.FirstTick, Is.EqualTo(Placed + fires.Single()));
    }
}
