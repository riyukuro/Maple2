using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Tests.Game;

// The sensor of a region that fires only once something enters it (onlySensingActive): basic/sensor, the level's
// sensorProperty (Unk_SkillSensor::LoadElement, skillleveldata.cpp:168-181). The client only loads it, so the region
// (FieldSkill) uses it: it looks in the sensor's shape, for a target that holds the sensor's buff and not its not-buff,
// from sensorStartDelay after it is placed, fires sensorSplashStartDelay after the look that found someone, and with
// sensorForceInvokeByInterval fires at its first interval though no one came.
public class SkillSensorTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int SensorBuff = 10300191, NotBuff = 10300196;

    private TestGameSession test = null!;
    private FieldManager Field => test.Session.Field!;
    private FieldPlayer Caster => test.Session.Player;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Caster, Field);
        Caster.Position = Vector3.Zero;
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
    }

    private FieldPlayer AddPlayer(int objectId, float x) {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, objectId);
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(other.Session.Player, Field);
        other.Session.Field = Field;
        other.Session.Player.Position = new Vector3(x, 0, 0);
        Field.Players[objectId] = other.Session.Player;
        return other.Session.Player;
    }

    private static void Hold(IActor holder, IActor caster, int id) {
        Buff buff = DisabledBuffTests.Held(BuffAttributeTests.Effect(id, DisabledBuffTests.Property), enabled: true);
        typeof(Buff).GetField("<Caster>k__BackingField", Any)!.SetValue(buff, caster);
        typeof(Buff).GetField("<Owner>k__BackingField", Any)!.SetValue(buff, holder);
        var buffs = (ConcurrentDictionary<int, List<Buff>>) typeof(BuffManager).GetField("buffs", Any)!.GetValue(holder.Buffs)!;
        buffs.GetOrAdd(id, _ => []).Add(buff);
    }

    private static SkillMetadataRange Cylinder(float distance, ApplyTargetType kinds, IncludeCasterType includeCaster = IncludeCasterType.Exclude) =>
        new(SkillRegion.Cylinder, distance, 150, 0, 0, 0, Vector3.Zero, Vector3.Zero, includeCaster, kinds, default);

    private static SkillMetadataSensor Sensor(SkillMetadataRange range, int startDelay = 0, int splashStartDelay = 0, bool force = false) =>
        new(range, startDelay, splashStartDelay, force);

    // A level with the sensor and, when given, one attack of the range (its look would find nothing that far).
    private static SkillMetadata Skill(SkillMetadataSensor? sensor, SkillMetadataRange? attackRange = null) {
        SkillMetadataAttack[] attacks = attackRange == null ? [] : [new SkillMetadataAttack("p0", 0, 1, 0, 0, 0, 0, [], null, attackRange, null!, null!, [], [])];
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, false), attacks, new Dictionary<string, byte>())],
            OnlyManualActiveSplash = false,
            Sensor = sensor,
        };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(10300193, 1, null, property, null!, level);
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    private FieldSkill Place(SkillMetadata skill, int delay = 0, int interval = 10_000, int removeDelay = 0, int fireCount = 1,
                             bool only = true, bool immediate = false) {
        SetTick(1_000);
        var splash = new SkillEffectMetadataSplash(Interval: interval, Delay: delay, RemoveDelay: removeDelay, UseDirection: true,
            ImmediateActive: immediate, NonTargetActive: false, OnlySensingActive: only, DependOnCasterState: false, Independent: false, Chain: null);
        return new FieldSkill(Field, 905, Caster, skill, fireCount, splash, Vector3.Zero) { Position = Vector3.Zero };
    }

    private void Update(FieldSkill region, long tick) {
        SetTick(tick);
        region.Update(tick);
    }

    // Med Kit 10600092: sensorStartDelay 1000, and in packets its region fires 1 s after it is placed.
    [Test]
    public void TheRegionLooksFromItsSensorStartDelay() {
        FieldSkill region = Place(Skill(Sensor(Cylinder(75, ApplyTargetType.Friendly), startDelay: 1_000)));
        Assert.That(region.NextTick, Is.EqualTo(2_000));
    }

    // Mirror Image 10800162: a sensor of 150 over attacks of 225. A look takes the sensor's shape, not the attacks'.
    [Test]
    public void TheRegionLooksInItsSensorShape() {
        AddPlayer(2, 200);
        FieldSkill region = Place(Skill(Sensor(Cylinder(300, ApplyTargetType.Friendly), splashStartDelay: 800), Cylinder(50, ApplyTargetType.Friendly)));
        Update(region, 1_000);
        Assert.Multiple(() => {
            Assert.That(region.Active, Is.True, "a player 200 away is in the sensor of 300");
            Assert.That(region.NextTick, Is.EqualTo(1_800), "it fires sensorSplashStartDelay after the look");
            Assert.That(region.FireCount, Is.EqualTo(1), "no fire yet");
        });

        FieldSkill far = Place(Skill(Sensor(Cylinder(150, ApplyTargetType.Friendly), splashStartDelay: 800), Cylinder(300, ApplyTargetType.Friendly)));
        Update(far, 1_000);
        Assert.That(far.Active, Is.False, "a player 200 away is outside the sensor of 150, though in the attacks' 300");
    }

    // Ice Cream Time 10300193: targetHasBuffID 10300191 with targetHasBuffOwner; 10300197 adds targetHasNotBuffID.
    [Test]
    public void TheSensorFindsOnlyATargetHoldingTheCastersBuffAndNotItsNotBuff() {
        FieldPlayer other = AddPlayer(2, 100);
        FieldPlayer third = AddPlayer(3, 5_000);
        SkillMetadataRange range = Cylinder(300, ApplyTargetType.Friendly) with {
            Select = new SkillMetadataRangeSelect(2, SensorBuff, true, false, false, default, 0),
            HasNotBuffId = NotBuff,
        };
        SkillMetadata skill = Skill(Sensor(range, splashStartDelay: 1), Cylinder(1, ApplyTargetType.Friendly));

        FieldSkill region = Place(skill);
        Update(region, 1_000);
        Assert.That(region.Active, Is.False, "no buff");

        Hold(other, third, SensorBuff);
        region = Place(skill);
        Update(region, 1_000);
        Assert.That(region.Active, Is.False, "the buff from someone else");

        Hold(other, Caster, SensorBuff);
        region = Place(skill);
        Update(region, 1_000);
        Assert.That(region.Active, Is.True, "the caster's buff");

        Hold(other, Caster, NotBuff);
        region = Place(skill);
        Update(region, 1_000);
        Assert.That(region.Active, Is.False, "the not-buff too");
    }

    // The ingest gives a data pack level the played client's sensor (10600292: range 300 at once for the pack's 225
    // after 2 s), but not whom it looks for, which the client leaves out; a client skill without one leaves the pack's.
    [Test]
    public void ThePlayedClientsSensorIsTaken() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <skill id="10600292"><basic><sensor rangeType="cylinder" distance="300" height="150" sensorSplashStartDelay="1" /></basic></skill>
            """);
        SkillMetadataSensor pack = Sensor(Cylinder(225, ApplyTargetType.Hostile, IncludeCasterType.Priority), splashStartDelay: 1) with { StartDelay = 2_000 };

        SkillMetadataSensor sensor = PlayedClientSkills.WithSensor(pack, document.DocumentElement!)!;

        Assert.Multiple(() => {
            Assert.That((sensor.Range.Distance, sensor.StartDelay, sensor.SplashStartDelay), Is.EqualTo((300f, 0, 1)));
            Assert.That((sensor.Range.ApplyTarget, sensor.Range.IncludeCaster), Is.EqualTo((ApplyTargetType.Hostile, IncludeCasterType.Priority)));
        });
        document.LoadXml("<skill id=\"1\"><basic /></skill>");
        Assert.That(PlayedClientSkills.WithSensor(pack, document.DocumentElement!), Is.SameAs(pack));
    }

    // A pet snare 93000002: a friendly sensor with includeCaster over attacks on hungry mobs. Its look takes the
    // attacks' kinds: neither its player standing on it nor another player sets it off.
    [Test]
    public void TheSensorLooksForTheKindsItsAttacksHit() {
        AddPlayer(2, 10);
        FieldSkill region = Place(Skill(Sensor(Cylinder(25, ApplyTargetType.Friendly, IncludeCasterType.Priority), splashStartDelay: 1),
            Cylinder(150, ApplyTargetType.HungryMobs, IncludeCasterType.Priority)));
        Update(region, 1_000);
        Assert.That(region.Active, Is.False);
    }

    // A fire the sensor has started is not dropped by the region's life ending before it: a life of 500 ms, found at
    // 400 ms, fires at 1200 ms.
    [Test]
    public void AFireAfterSensorSplashStartDelayOutlivesTheRegionsLife() {
        AddPlayer(2, 100);
        FieldSkill region = Place(Skill(Sensor(Cylinder(300, ApplyTargetType.Friendly), splashStartDelay: 800)), delay: 500, interval: 0);
        Update(region, 1_400);
        Assert.That(region.NextTick, Is.EqualTo(2_200));
        Update(region, 2_200);
        Assert.Multiple(() => {
            Assert.That(region.FireCount, Is.EqualTo(0), "fired");
            Assert.That(region.NextTick, Is.EqualTo(long.MaxValue));
        });
    }

    // Booby Trap 10600292: sensorForceInvokeByInterval, interval 20000, fireCount 1. No one comes: it fires at 20 s.
    [Test]
    public void AForcedSensorFiresAtItsFirstIntervalThoughNoOneCame() {
        FieldSkill region = Place(Skill(Sensor(Cylinder(225, ApplyTargetType.Hostile), force: true)), interval: 20_000, removeDelay: 200);
        Update(region, 1_000);
        Update(region, 20_999);
        Assert.That(region.FireCount, Is.EqualTo(1), "not before its interval");
        Update(region, 21_000);
        Assert.Multiple(() => {
            Assert.That(region.Active, Is.True);
            Assert.That(region.FireCount, Is.EqualTo(0), "fired at 20 s");
        });
    }

    // Without the flag (Med Kit 10600092) the region fires on no one: its life ends it.
    [Test]
    public void AnUnforcedSensorNeverFiresOnNoOne() {
        FieldSkill region = Place(Skill(Sensor(Cylinder(75, ApplyTargetType.Hostile))), interval: 20_000, removeDelay: 200);
        Update(region, 21_000);
        Update(region, 21_201);
        Assert.Multiple(() => {
            Assert.That(region.Active, Is.False);
            Assert.That(region.Enabled, Is.False);
        });
    }

    // 50100161 (delay 99999000, no onlySensingActive) fires in packets 0.7 to 0.8 s after it is placed, on a target.
    [Test]
    public void ASensorBringsAnyRegionsFireForward() {
        FieldPlayer other = AddPlayer(2, 5_000);
        FieldSkill region = Place(Skill(Sensor(Cylinder(115, ApplyTargetType.Friendly))), delay: 99_999_000, interval: 0, only: false);
        Update(region, 1_015);
        Assert.That(region.FireCount, Is.EqualTo(1), "no one there");

        other.Position = new Vector3(50, 0, 0);
        Update(region, 1_750);
        Assert.That(region.FireCount, Is.EqualTo(0), "fired on the look that found someone");
        SetTick(1_950);
        Assert.That(region.Enabled, Is.True, "stands 200 ms after its last fire");
        SetTick(1_951);
        Assert.That(region.Enabled, Is.False, "and is gone");
    }

    // 50100730 (delay 23000) fires in packets at 23 s when no one came, and its placement packet names that time.
    [Test]
    public void ARegionWithASensorStillFiresAtItsOwnTime() {
        FieldSkill region = Place(Skill(Sensor(Cylinder(115, ApplyTargetType.Hostile))), delay: 23_000, interval: 0, only: false);
        byte[] packet = RegionSkillPacket.Add(region).ToArray();
        Assert.That(BitConverter.ToInt32(packet, 11), Is.EqualTo(24_000));
        Update(region, 1_015);
        Update(region, 23_999);
        Assert.That(region.FireCount, Is.EqualTo(1));
        Update(region, 24_000);
        Assert.That(region.FireCount, Is.EqualTo(0));
    }

    // 40214002 (immediateActive, delay 1500) fires when it is placed, whoever is there (6 of 6 in packets).
    [Test]
    public void AnImmediateRegionDoesNotWaitForItsSensor() {
        FieldSkill region = Place(Skill(Sensor(Cylinder(115, ApplyTargetType.Hostile))), delay: 1_500, interval: 0, only: false, immediate: true);
        Update(region, 1_000);
        Assert.That(region.FireCount, Is.EqualTo(0));
    }
}
