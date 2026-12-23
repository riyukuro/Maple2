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

// When a region skill leaves the field: a step or two after its last fire, or after the npc that placed it left. The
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

    private void NpcLeaves() {
        Field.RemoveNpc(npc.ObjectId);
        Field.Scheduler.InvokeAll();
        Assert.That(Field.Mobs.ContainsKey(npc.ObjectId) || Field.Npcs.ContainsKey(npc.ObjectId), Is.False);
        // The last step of the removal: a step that throws is only logged.
        Assert.That(test.TakeSent().Select(TestGameSession.Op), Has.Member(SendOp.FieldRemoveNpc));
    }

    private bool Stands(FieldSkill region) => Field.DebugFieldSkills.Contains(region);

    // 99999731, placed by 50002466: 240 fires every 500 ms, two minutes. In packets it stops with its npc.
    [Test]
    public void ARegionEndsWithItsNpc() {
        StartCaster(["Idle_A"], AreaSkill());
        FieldSkill region = Place(240, 500);
        Assert.That(RunTo(1_800), Has.Count.EqualTo(3));

        NpcLeaves();
        Assert.That(RunTo(1_980), Is.Empty);
        Assert.That(Stands(region), Is.True, "it stands a moment longer");
        Assert.That(RunTo(10_000), Is.Empty, "no fire after its npc left");
        Assert.That(Stands(region), Is.False);
    }

    // 60200012 (delays up to 4500), placed by a boss that left within the delay: no fire at all in packets.
    [Test]
    public void ARegionWaitingForItsFirstFireEndsToo() {
        StartCaster(["Idle_A"], AreaSkill());
        FieldSkill region = Place(1, 1_000, 4_500);
        RunTo(1_005);
        NpcLeaves();
        Assert.That(RunTo(8_000), Is.Empty);
        Assert.That(Stands(region), Is.False);
    }

    // The npc lies dead for a while before it leaves: its region goes on until then.
    [Test]
    public void ARegionOfADeadNpcFiresUntilItLeaves() {
        StartCaster(["Idle_A"], AreaSkill());
        Place(20, 500);
        npc.Stats.Values[Maple2.Model.Enum.BasicAttribute.Health].Current = 0;
        Assert.That(npc.Stats.Values[Maple2.Model.Enum.BasicAttribute.Health].Current, Is.Zero);
        Assert.That(RunTo(2_100), Has.Count.EqualTo(4));
    }

    // Another npc's region is not touched, nor one of an independent row (90000603, 1201 fires).
    [Test]
    public void AnIndependentRegionStaysWithoutItsNpc() {
        StartCaster(["Idle_A"], AreaSkill());
        FieldSkill region = Place(10, 500, independent: true);
        RunTo(1_800);
        NpcLeaves();
        Assert.That(RunTo(5_100), Has.Count.EqualTo(7));
        Assert.That(Stands(region), Is.True);
    }

    [Test]
    public void AnotherNpcLeavingEndsNoRegion() {
        StartCaster(["Idle_A"], AreaSkill());
        Place(10, 500);
        FieldNpc other = Field.SpawnNpc(npc.Value.Metadata, new Vector3(2000, 0, 0), Vector3.Zero)!;
        Field.RemoveNpc(other.ObjectId);
        Assert.That(RunTo(5_100), Has.Count.EqualTo(10));
    }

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

    // The area does not move, so its shapes are made once: with many points a fire that builds them again allocates
    // over 100 bytes for each.
    [Test]
    public void AFireDoesNotBuildItsShapesAgain() {
        StartCaster(["Idle_A"], AreaSkill());
        Vector3[] points = Enumerable.Range(0, 500).Select(i => Away + new Vector3(i * 150, 0, 0)).ToArray();
        var splash = new SkillEffectMetadataSplash(Interval: 100, Delay: 0, RemoveDelay: 0, UseDirection: false,
            ImmediateActive: false, NonTargetActive: false, OnlySensingActive: false, DependOnCasterState: false, Independent: false, Chain: null);
        var region = new FieldSkill(Field, 905, npc, AreaSkill(), 100, splash, points) { Position = Away };
        void Fire(int i) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Placed + i * 100);
            region.Update(Placed + i * 100);
        }
        for (int i = 1; i <= 5; i++) {
            Fire(i);
        }
        test.TakeSent();
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 6; i <= 25; i++) {
            Fire(i);
        }
        long each = (GC.GetAllocatedBytesForCurrentThread() - start) / 20;
        TestContext.Out.WriteLine($"{each} bytes a fire");
        Assert.That(region.FireCount, Is.EqualTo(75));
        Assert.That(each, Is.LessThan(500 * 100));
    }
}
