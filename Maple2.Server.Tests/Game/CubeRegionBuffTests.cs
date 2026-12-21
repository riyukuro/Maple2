using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// A map's speed floor (a cube skill block, Ms2CubeSkill): Crazy Runners places 70000008 (Movement Speed Up) and
// 70000009 (slow) cubes. The skill's one attack is a box of width 100, depth 50 ahead and 50 behind (rangeAdd y), 70
// high, apply target 5, no damage, and gives its own buff to each target (owner 1, target 2). Placed as the field
// places a cube skill (FieldManager.AddCubeSkill, one block above the cube) and fired, it gives the buff to a player
// standing on the cube and to no one beside it.
public class CubeRegionBuffTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int SpeedUp = 70000008;

    private TestGameSession test = null!;
    private FieldManager Field => test.Session.Field!;
    private FieldPlayer Player => test.Session.Player;

    private static BeginCondition Always => new(0, 0, Gender.All, [], 1, 0, 0, 0, false, false, false, true, false, true, [],
        new Dictionary<BasicAttribute, long>(), [], [], [], [], null, null, null, null);

    private static SkillMetadata Floor() {
        var range = new SkillMetadataRange(SkillRegion.Box, 50, 70, 100, 0, 0, new Vector3(0, 50, 0), default, IncludeCasterType.Exclude,
            ApplyTargetType.RegionBuff, SkillTargetType.None);
        var arrow = new SkillMetadataArrow(Overlap: false, Explosion: false, RayPhysXTest: false, NonTarget: SkillTargetType.None,
            BounceType: BounceType.None, BounceCount: 0, BounceRadius: 0, BounceOverlap: false,
            Collision: default, CollisionAdd: default, RayType: 0);
        var damage = new SkillMetadataDamage(0, 0, 1, 0, false, 0, 0, false, null);
        var buff = new SkillEffectMetadata(1, [new SkillEffectMetadata.Skill(SpeedUp, 1)],
            new SkillEffectMetadataCondition(Always, SkillTargetType.Owner, SkillTargetType.Target, 1, false), null);
        var attack = new SkillMetadataAttack("p0", 0, 50, 0, 0, 0, 0, [], null, range, arrow, damage, [buff], []);
        var motion = new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, true), [attack],
            new Dictionary<string, byte> { ["p0"] = 0 });
        var level = (SkillMetadataLevel) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [motion],
        };
        var property = (SkillMetadataProperty) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var state = (SkillMetadataState) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataState));
        return new SkillMetadata(SpeedUp, 1, "Movement Speed Up", property, state, level);
    }

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        AdditionalEffectMetadata effect = BuffAttributeTests.Effect(SpeedUp, DisabledBuffTests.Property with { DurationTick = 2000 }) with {
            Status = DisabledBuffTests.Effect(SpeedUp, rates: new Dictionary<BasicAttribute, float> { [BasicAttribute.MovementSpeed] = 3 }).Status,
        };
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(Field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(Field, new FieldActor(Field, 99, Field.Metadata, null!));
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(Player, Field);
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(Player, new ConcurrentDictionary<int, DamageRecordTarget>());
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(Player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(Player, new RegenClock());
        typeof(FieldManager).GetField("cubeSkills", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldSkill>());
        Field.Players[Player.ObjectId] = Player;
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() => Field.FieldActor.Dispose();

    // The cube at (300, 300, 600); the player stands on its top (z + 150) at the given x, y offset.
    [TestCase(0, 0, 1)]
    [TestCase(60, -60, 1)]
    [TestCase(200, 0, 0)]
    public void APlayerOnASpeedFloor_GetsItsBuff(float dx, float dy, int held) {
        var cube = new Vector3(300, 300, 600);
        typeof(FieldManager).GetMethod("AddCubeSkill", Any)!.Invoke(Field, [Floor(), cube, Vector3.Zero]);
        FieldSkill floor = Field.DebugCubeSkills.Single();
        Player.Position = cube + new Vector3(dx, dy, 150);

        floor.Update(floor.NextTick);

        Assert.That(Player.Buffs.EnumerateBuffs(SpeedUp).Count(), Is.EqualTo(held));
    }
}
