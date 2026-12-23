using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A region with dependOnCasterState, shaped on Rune Blader 10900152 (7 fires, the first as it is placed, 200 ms apart: its interval of 150 in packets),
// ends at its next fire once its caster left the skill state. GMS2 packets show it on the state the client syncs: a
// caster who goes on to the next cast keeps the region, one who walks on, jumps or is hit loses it.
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
    public void ItEndsAtTheNextFireAfterTheCasterLeft(ActorState state) {
        Sync(ActorState.PcSkill);
        FieldSkill region = Place();
        Run(region, 1_000);
        Run(region, 1_200);
        Assert.That(region.FireCount, Is.EqualTo(5));

        Sync(state);
        Run(region, 1_250);
        Assert.That(Held, Contains.Key(905), "no fire is due yet");
        Run(region, 1_400);
        Assert.That(Held, Does.Not.ContainKey(905));
        Assert.That(region.FireCount, Is.EqualTo(5), "no fire after the caster left");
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
    [TestCase(ActorState.PcSkill, false, false, false, ExpectedResult = true)]
    [TestCase(ActorState.Walk, false, false, false, ExpectedResult = false)]
    [TestCase(ActorState.Walk, true, false, false, ExpectedResult = true)]
    [TestCase(ActorState.PcSkill, true, true, false, ExpectedResult = false)]
    [TestCase(ActorState.PcSkill, true, false, true, ExpectedResult = false)]
    public bool WhoHoldsRegions(ActorState synced, bool cast, bool dead, bool stunned) => SkillCastRules.HoldsRegions(synced, cast, dead, stunned);
}
