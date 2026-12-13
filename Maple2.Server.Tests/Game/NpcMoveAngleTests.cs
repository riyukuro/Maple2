using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Tests.Ingest;

namespace Maple2.Server.Tests.Game;

// A motion's moveangle turns the way its movedistance moves the npc: the client turns the motion's direction from the
// caster's facing by moveangle about the up axis (CMotionController::vfunc_5, CArcMotionController::vfunc_2,
// MovementState.CastMoveDirection). Retail GMS2: Orde 29000218's 49301532 (moveangle 180, movedistance 450) moved it
// 449 units straight back from its facing, 49301533 (135, 250) 248 units at 134.9 degrees counter-clockwise from it.
public class NpcMoveAngleTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_A"];

    private static readonly Dictionary<string, (string Name, float Time)[]> DashKeys = new() {
        ["Attack_01_A"] = [("move0", 0.5f), ("move1", 1.5f), ("end", 2.5f)],
    };

    // Runs the animation and the npc's movement update in 100 ms steps from the cast's start for the given ms.
    private void Play(int ms) {
        long start = Field.FieldTick;
        for (int elapsed = 0; elapsed <= ms; elapsed += 100) {
            long tick = start + elapsed;
            typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Animation.Update(tick);
            npc.MovementState.Update(tick);
        }
    }

    private static SkillMetadata Turned(SkillMetadata skill, float moveAngle) {
        SkillMetadataMotion motion = skill.Data.Motions[0];
        return skill with {
            Data = skill.Data with {
                Motions = [motion with { MotionProperty = motion.MotionProperty with { MoveAngle = moveAngle } }],
            },
        };
    }

    // Casts the skill from the given facing (degrees about the up axis) and plays its dash: the npc's move, from where
    // it stood, and its facing's front axis at the cast.
    private (Vector3 Moved, Vector3 Front) Dash(int id, float moveDistance, float moveAngle, float rotation) {
        StartCaster(Rig, DashKeys, Turned(Skill(id, moveDistance, ("Attack_01_A", "p0")), moveAngle));
        npc.Rotation = new Vector3(0, 0, rotation);
        Vector3 start = npc.Position;
        Vector3 front = npc.Transform.FrontAxis;
        Cast(id);
        Play(2600);
        return (npc.Position - start, front);
    }

    private static float Degrees(Vector3 v) => (MathF.Atan2(v.Y, v.X) * 180f / MathF.PI + 360f) % 360f;

    // 49301532: moveangle 180 moves the npc straight back by its movedistance.
    [Test]
    public void MoveAngle180_DashesTheNpcStraightBack() {
        (Vector3 moved, Vector3 front) = Dash(49301532, 450f, 180f, 256.7f);

        Assert.Multiple(() => {
            Assert.That(moved.Length(), Is.EqualTo(450).Within(5));
            Assert.That(Vector3.Dot(Vector3.Normalize(moved), front), Is.LessThan(-0.99f));
        });
    }

    // 49301533 as retail cast it: facing 256.7 degrees (its front at 166.7 degrees), moveangle 135 moves it at 301.7.
    [Test]
    public void MoveAngle135_DashesTheNpcTurnedCounterClockwise() {
        (Vector3 moved, Vector3 front) = Dash(49301533, 250f, 135f, 256.7f);

        Assert.Multiple(() => {
            Assert.That(Degrees(front), Is.EqualTo(166.7f).Within(0.5f), "the front axis of the retail facing");
            Assert.That(moved.Length(), Is.EqualTo(250).Within(5));
            Assert.That(Degrees(moved), Is.EqualTo(301.7f).Within(1f));
        });
    }

    // No moveangle (every other dash) keeps the facing.
    [Test]
    public void NoMoveAngle_DashesAlongTheFacing() {
        (Vector3 moved, Vector3 front) = Dash(50100010, 300f, 0f, 256.7f);

        Assert.That(Vector3.Dot(Vector3.Normalize(moved), front), Is.GreaterThan(0.99f));
    }

    [Test]
    public void CastMoveDirection_TurnsCounterClockwiseAboutUp() {
        Vector3 turned = MovementState.CastMoveDirection(Vector3.UnitX, 90f);

        Assert.Multiple(() => {
            Assert.That(turned.X, Is.EqualTo(0).Within(1e-5f));
            Assert.That(turned.Y, Is.EqualTo(1).Within(1e-5f));
            Assert.That(turned.Z, Is.EqualTo(0).Within(1e-5f));
        });
    }

    // Every motion of the data pack with a moveangle, as the ingest maps it (SkillMapper, with the played client when
    // MS2_PLAYED_CLIENT_XML is set): the stored motion keeps the pack's moveangle, and an npc casting it from the retail
    // facing moves by its movedistance along the facing turned by that angle. Needs MS2_DATA_FOLDER (the data pack's
    // folder, with Xml.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes them: Assert.Ignore without the data pack.
    [Test]
    public void EveryMoveAngleMotionDashesTurned() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        // The pack's moveangle rows by skill, level and the motion's place in the level (a level the pack holds under
        // several features gives each of its angles).
        var pack = new Dictionary<(int, short, int), HashSet<float>>();
        var mapped = new List<(int Skill, short Level, int Motion, SkillMetadataMotionProperty Property)>();
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? enabled = FeatureLevels.PlayedEnabled(played, locale, env, out int _);
                if (enabled != null) {
                    FeatureLocaleFilter.Features = enabled;
                }
            }
            foreach ((int id, string _, SkillData data) in new SkillParser(reader, "en").Parse()) {
                foreach (SkillLevelData level in data.level) {
                    for (int i = 0; i < level.motion.Count; i++) {
                        float angle = level.motion[i].motionProperty.moveangle;
                        if (!pack.TryGetValue((id, level.value, i), out HashSet<float>? angles)) {
                            pack[(id, level.value, i)] = angles = [];
                        }
                        angles.Add(angle);
                    }
                }
            }
            foreach (StoredSkillMetadata skill in MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                         language => new SkillMapper(reader, language, played))) {
                foreach ((short level, SkillMetadataLevel data) in skill.Levels) {
                    for (int i = 0; i < data.Motions.Length; i++) {
                        mapped.Add((skill.Id, level, i, data.Motions[i].MotionProperty));
                    }
                }
            }
        } finally {
            FeatureLocaleFilter.Features = features;
        }

        var failures = new List<string>();
        int packRows = pack.Count(row => row.Value.Any(angle => angle != 0));
        foreach (((int id, short level, int motion), HashSet<float> angles) in pack.Where(row => row.Value.Any(angle => angle != 0))) {
            (int, short, int, SkillMetadataMotionProperty) stored = mapped.FirstOrDefault(row => row.Skill == id && row.Level == level && row.Motion == motion);
            if (stored.Item4 == null) {
                continue;
            }
            if (!angles.Contains(stored.Item4.MoveAngle)) {
                failures.Add($"{id} level {level} motion {motion}: stored moveangle {stored.Item4.MoveAngle}, the pack's {string.Join("/", angles)}");
            }
        }
        List<(int Skill, short Level, int Motion, SkillMetadataMotionProperty Property)> turned = mapped.Where(row => row.Property.MoveAngle != 0).ToList();
        // Orde 29000218's 49301532 and 25022800's 60077142, both straight back.
        Assert.That(turned.Where(row => row.Property.MoveAngle == 180).Select(row => row.Skill), Is.SupersetOf(new[] { 49301532, 60077142 }));

        int dashes = 0;
        foreach ((int id, short level, int motion, SkillMetadataMotionProperty property) in turned) {
            if (property.MoveDistance <= 0) {
                continue;
            }
            (Vector3 moved, Vector3 front) = Dash(id, property.MoveDistance, property.MoveAngle, 256.7f);
            Vector3 expected = MovementState.CastMoveDirection(front, property.MoveAngle);
            float turn = MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(front), Vector3.Normalize(moved)), -1f, 1f)) * 180f / MathF.PI;
            if (moved.Length() < property.MoveDistance - 5 || moved.Length() > property.MoveDistance + 5
                || Vector3.Dot(Vector3.Normalize(moved), expected) < 0.99f) {
                failures.Add($"{id} level {level} motion {motion} (moveangle {property.MoveAngle}, movedistance {property.MoveDistance}): moved {moved.Length():0} units {turn:0.0} degrees from the facing");
            }
            dashes++;
        }
        TestContext.Out.WriteLine($"moveangle motions: {packRows} in the pack, {turned.Count} stored ({dashes} with a movedistance dashed): "
                                  + string.Join(", ", turned.Select(row => $"{row.Skill}/{row.Level}/{row.Motion}@{row.Property.MoveAngle}").Distinct().Take(40)));
        Assert.That(failures, Is.Empty);
    }
}
