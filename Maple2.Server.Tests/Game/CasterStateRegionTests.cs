using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A region with dependOnCasterState, shaped on Rune Blader 10900152 (7 fires, the first as it is placed, 200 ms
// apart: its interval of 150 in packets), gives no more fires once its caster left the skill state and goes 200 ms after the fire that does not come. GMS2
// packets show it on the state the client syncs: a caster who goes on to the next cast keeps the region, one who walks
// on, jumps or is hit loses it.
public class CasterStateRegionTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private FieldManager Field => test.Session.Field!;
    private FieldPlayer Caster => test.Session.Player;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000023));
        typeof(FieldManager).GetField("fieldSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        typeof(FieldManager).GetField("removedSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, (FieldSkill, long)>());
        // What a state sync reads: the player's field, the distances walked, and map bounds that hold the player.
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldPlayer).GetField("stateSyncDistanceTracking", Any)!.SetValue(test.Session.Player, new Dictionary<ActorState, float>());
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", Any)!.SetValue(entities,
            new Prism(new Circle(Vector2.Zero, 100000), -100000, 200000));
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(Field, entities);
    }

    // A level with no attack: a fire reaches no one and sends nothing.
    private static SkillMetadata Skill() {
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, false), [], new Dictionary<string, byte>())],
            OnlyManualActiveSplash = false,
        };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(10900152, 1, null, property, null!, level);
    }

    private FieldSkill Place(bool depends = true) {
        SetTick(1_000);
        var splash = new SkillEffectMetadataSplash(Interval: 200, Delay: 0, RemoveDelay: 300, UseDirection: true,
            ImmediateActive: true, NonTargetActive: false, OnlySensingActive: false, DependOnCasterState: depends, Independent: false, Chain: null);
        var region = new FieldSkill(Field, 905, Caster, Skill(), 7, splash, Vector3.Zero) { Position = Vector3.Zero };
        Held[905] = region;
        return region;
    }

    private ConcurrentDictionary<int, FieldSkill> Held =>
        (ConcurrentDictionary<int, FieldSkill>) typeof(FieldManager).GetField("fieldSkills", Any)!.GetValue(Field)!;

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    private void Run(FieldSkill region, long tick) {
        SetTick(tick);
        if (Held.ContainsKey(905)) {
            region.Update(tick);
        }
    }

    private void Sync(ActorState state) => Caster.OnStateSync(new StateSync { State = state, Position = Caster.Position });

    [TestCase(ActorState.Idle)]
    [TestCase(ActorState.Walk)]
    [TestCase(ActorState.Jump)]
    [TestCase(ActorState.Hit)]
    [TestCase(ActorState.Stun)]
    public void ItEndsAfterTheCasterLeft(ActorState state) {
        Sync(ActorState.PcSkill);
        FieldSkill region = Place();
        Run(region, 1_000);
        Run(region, 1_200);
        Assert.That(region.FireCount, Is.EqualTo(5));

        Sync(state);
        Run(region, 1_250);
        Assert.That(Held, Contains.Key(905), "no fire is due yet");
        Run(region, 1_400);
        Run(region, 1_599);
        Assert.That(Held, Contains.Key(905), "it waits for its caster");
        Run(region, 1_600);
        Assert.That(Held, Does.Not.ContainKey(905));
        Assert.That(region.FireCount, Is.EqualTo(5), "no fire after the caster left");
    }

    // A step between two casts: the due fire comes as the caster is back in the skill state (GMS2 regions of 10900156,
    // due at 200, fire at 217 to 306). Before, the region was gone at the due fire and the rest of its hits with it.
    [Test]
    public void AStepBetweenTwoCastsHoldsAFireBack() {
        Sync(ActorState.PcSkill);
        FieldSkill region = Place();
        Run(region, 1_000);
        Sync(ActorState.Walk);
        Run(region, 1_200);
        Assert.That(region.FireCount, Is.EqualTo(6), "no fire while the caster walks");
        Caster.CastTaken();
        Run(region, 1_300);
        Assert.That(region.FireCount, Is.EqualTo(5), "the held fire comes with the cast");

        // The next step has the whole wait again.
        Sync(ActorState.Walk);
        Run(region, 1_500);
        Run(region, 1_650);
        Assert.That(Held, Contains.Key(905));
        Sync(ActorState.PcSkill);
        Run(region, 1_660);
        Assert.That(region.FireCount, Is.EqualTo(4));
    }

    // A cast of 500 ms whose region fires for 1.2 s: the client goes back to idle at the motion's end, and its last sync
    // may come a little before that. A cast left earlier loses its region.
    [TestCase(1_399, false)]
    [TestCase(1_400, true)]
    [TestCase(1_520, true)]
    public void ACastPlayedToItsEndKeepsItsRegion(long leftAt, bool kept) {
        SetTick(1_000);
        Caster.CastTaken(castUid: 5, motionMs: 500);
        FieldSkill region = Place();
        Sync(ActorState.PcSkill);
        Run(region, 1_000);
        SetTick(leftAt);
        Sync(ActorState.Idle);
        for (long tick = 1_600; tick <= 2_200; tick += 200) {
            Run(region, tick);
        }
        Assert.That(Held.ContainsKey(905), Is.EqualTo(kept));
        Assert.That(region.FireCount, kept ? Is.LessThan(6) : Is.EqualTo(6));
    }

    // The first cast is cut by a second one that is played to its end: that end does not count for the first's region.
    [Test]
    public void TheEndOfAnotherCastDoesNotKeepIt() {
        SetTick(1_000);
        Caster.CastTaken(castUid: 5, motionMs: 5_000);
        FieldSkill region = Place();
        Sync(ActorState.PcSkill);
        Run(region, 1_000);
        Caster.CastTaken(castUid: 6, motionMs: 100);
        SetTick(1_150);
        Sync(ActorState.Idle);
        Assert.Multiple(() => {
            Assert.That(Caster.HoldsRegion(6), Is.True);
            Assert.That(Caster.HoldsRegion(5), Is.False);
        });
        Run(region, 1_200);
        Run(region, 1_400);
        Assert.That(Held, Does.Not.ContainKey(905));
        Assert.That(region.FireCount, Is.EqualTo(6));
    }

    // A motion of no known length has no end: leaving the skill state ends the region.
    [Test]
    public void AMotionOfNoKnownLengthIsNotPlayedOut() {
        SetTick(1_000);
        Caster.CastTaken(castUid: 5, motionMs: 0);
        SetTick(1_000_000);
        Sync(ActorState.Idle);
        Assert.That(Caster.HoldsRegion(5), Is.False);
    }

    // A caster who changes the map or logs out syncs no more: its last state would hold the region for its whole life.
    [Test]
    public void ItEndsWhenItsCasterLeavesTheField() {
        // What the leave reads that the fixture's field does not set.
        typeof(FieldManager).GetField("<GameStorage>k__BackingField", Any)!.SetValue(Field, test.Storage);
        typeof(FieldManager).GetField("fieldReactors", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldReactor>());
        typeof(FieldManager).GetField("<Rps>k__BackingField", Any)!.SetValue(Field, new RpsMatchTable());
        typeof(FieldManager).GetField("<CoupleDance>k__BackingField", Any)!.SetValue(Field, new CoupleDanceMatchTable());
        test.Session.Ride = new RideManager(test.Session);
        FieldManager field = Field;
        ConcurrentDictionary<int, FieldSkill> held = Held;
        Sync(ActorState.PcSkill);
        FieldSkill region = Place();
        Run(region, 1_000);
        Held[906] = Place(depends: false);
        FieldSkill other = Held[906];
        Held[905] = region;
        Assert.That(field.RemovePlayer(Caster.ObjectId, out _), Is.True);
        Assert.Multiple(() => {
            Assert.That(region.Spent, Is.True, "no more fires");
            Assert.That(other.Spent, Is.False, "a region without the flag goes on");
        });
        // It goes 200 ms later, as the region of an npc that left does.
        FieldInfo clock = typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!;
        clock.SetValue(field, 1_200L);
        region.Update(1_200);
        Assert.That(held, Contains.Key(905));
        clock.SetValue(field, 1_201L);
        region.Update(1_201);
        Assert.That(held, Does.Not.ContainKey(905));
    }

    [Test]
    public void TheNextCastKeepsIt() {
        Sync(ActorState.PcSkill);
        FieldSkill region = Place();
        Run(region, 1_000);
        // The client syncs the walk between two casts and casts in the same moment.
        Sync(ActorState.Walk);
        Caster.CastTaken();
        Run(region, 1_200);
        Sync(ActorState.PcSkill);
        Run(region, 1_400);
        Assert.That(Held, Contains.Key(905));
        Assert.That(region.FireCount, Is.EqualTo(4));
    }

    // Its fires spent, it stays for its remove delay whatever the caster does.
    [Test]
    public void ANormalEndLeavesItItsLife() {
        Sync(ActorState.PcSkill);
        FieldSkill region = Place();
        for (long tick = 1_000; tick <= 2_200; tick += 200) {
            Run(region, tick);
        }
        Assert.That(region.FireCount, Is.EqualTo(0));
        Sync(ActorState.Idle);
        Run(region, 2_400);
        Assert.That(Held, Contains.Key(905));
        Run(region, 2_700);
        Assert.That(Held, Does.Not.ContainKey(905));
    }

    // A region path that comes after the cast ended: the fire at its placing is given, the later ones are not.
    [Test]
    public void PlacedAfterTheCastEnded_ItFiresOnce() {
        Sync(ActorState.Idle);
        FieldSkill region = Place();
        Run(region, 1_000);
        Assert.That(region.FireCount, Is.EqualTo(6));
        Run(region, 1_200);
        Run(region, 1_400);
        Assert.That(region.FireCount, Is.EqualTo(6));
        Assert.That(Held, Does.Not.ContainKey(905));
    }

    [Test]
    public void ARegionWithoutTheFlagGoesOn() {
        Sync(ActorState.PcSkill);
        FieldSkill region = Place(depends: false);
        Run(region, 1_000);
        Sync(ActorState.Idle);
        Run(region, 1_200);
        Assert.That(region.FireCount, Is.EqualTo(5));
        Assert.That(Held, Contains.Key(905));
    }

    // Death and a stun the server holds count whatever the client syncs.
    [TestCase(ActorState.PcSkill, false, false, false, false, ExpectedResult = true)]
    [TestCase(ActorState.Walk, false, false, false, false, ExpectedResult = false)]
    [TestCase(ActorState.Walk, true, false, false, false, ExpectedResult = true)]
    [TestCase(ActorState.Walk, false, true, false, false, ExpectedResult = true)]
    [TestCase(ActorState.PcSkill, true, true, true, false, ExpectedResult = false)]
    [TestCase(ActorState.PcSkill, true, true, false, true, ExpectedResult = false)]
    public bool WhoHoldsRegions(ActorState synced, bool cast, bool playedOut, bool dead, bool stunned) =>
        SkillCastRules.HoldsRegions(synced, cast, playedOut, dead, stunned);
}
