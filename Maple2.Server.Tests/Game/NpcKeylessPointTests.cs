using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model.ActorStateComponent;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// An npc motion whose attack point its sequence has no key for: the attack fires at the sequence's end key, before the
// next motion starts (MovementState.AttacksAtKey). Retail GMS2: Alvanos 21421218's 40600128 hit at the end key of
// Attack_01_F and Attack_02_F of 23000085_B_Mevidic, neither of which has a p0 key.
[NonParallelizable]
public class NpcKeylessPointTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_F", "Attack_02_F"];
    private static readonly Dictionary<string, (string Name, float Time)[]> MevidicKeys = new() {
        ["Attack_01_F"] = [("emo_skill", 0.1f), ("end", 1.2f)],
        ["Attack_02_F"] = [("emo_skill", 0.1f), ("end", 0.7f)],
    };
    private static readonly Dictionary<string, (string Name, float Time)[]> KeyedKeys = new() {
        ["Attack_01_F"] = [("p0", 0.5f), ("end", 1.2f)],
    };

    // Barkhant 23000068's 50101114 on Attack_01_H: p0 at 0.5 s, after the end key at 0.27 s.
    private static readonly Dictionary<string, (string Name, float Time)[]> LateKeys = new() {
        ["Attack_01_F"] = [("emo_skill", 0.1f), ("end", 0.27f), ("p0", 0.5f)],
    };

    private void InTheBox() {
        test.Session.Player.Position = new Vector3(950, 0, 0);
        test.TakeSent();
    }

    // The point has no key in the sequence: the end key hits the player in the box.
    [Test]
    public void KeylessPoint_HitsAtTheEndKey() {
        StartCaster(Rig, MevidicKeys, Skill(50100021, ("Attack_01_F", "p0")));
        Cast(50100021);
        InTheBox();

        npc.MovementState.StateSkillEvent("emo_skill");
        Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0), "no hit before the end key");

        npc.MovementState.StateSkillEvent("end");
        Assert.That(Sent(SendOp.SkillDamage, out _), Is.GreaterThan(0));
    }

    // A keyed point hits at its key and not again at the end.
    [Test]
    public void KeyedPoint_HitsAtItsKeyOnly() {
        StartCaster(Rig, KeyedKeys, Skill(50100022, ("Attack_01_F", "p0")));
        Cast(50100022);
        InTheBox();

        npc.MovementState.StateSkillEvent("p0");
        Assert.That(Sent(SendOp.SkillDamage, out _), Is.GreaterThan(0));

        npc.MovementState.StateSkillEvent("end");
        Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0));
    }

    // The point's key comes after the end key, so it never comes in the motion: the point fires at the end key, and not
    // again at its own key.
    [Test]
    public void PointKeyedAfterTheEnd_HitsAtTheEndKey() {
        StartCaster(Rig, LateKeys, Skill(50100024, ("Attack_01_F", "p0")));
        Cast(50100024);
        InTheBox();

        npc.MovementState.StateSkillEvent("p0");
        Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0), "no hit at a key past the end");

        npc.MovementState.StateSkillEvent("end");
        Assert.That(Sent(SendOp.SkillDamage, out _), Is.GreaterThan(0));
    }

    // Two keyless motions, as 40600128: the first motion's hit goes out before the second motion's use, and the second
    // hits at its own end.
    [Test]
    public void KeylessMotions_HitBeforeTheNextMotionStarts() {
        StartCaster(Rig, MevidicKeys, Skill(50100023, ("Attack_01_F", "p0"), ("Attack_02_F", "p0")));
        NpcTask task = Cast(50100023);
        InTheBox();

        npc.MovementState.StateSkillEvent("end");
        List<SendOp> ops = test.TakeSent().Select(TestGameSession.Op).Where(op => op is SendOp.SkillDamage or SendOp.SkillUse).ToList();
        Assert.Multiple(() => {
            Assert.That(ops, Does.Contain(SendOp.SkillDamage));
            Assert.That(ops, Does.Contain(SendOp.SkillUse));
            Assert.That(ops.IndexOf(SendOp.SkillDamage), Is.LessThan(ops.IndexOf(SendOp.SkillUse)));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Attack_02_F"));
        });

        npc.MovementState.StateSkillEvent("end");
        Assert.Multiple(() => {
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.GreaterThan(0));
            Assert.That(task.IsDone, Is.True);
        });
    }

    // Every npc skill motion of the data pack, as the ingest maps the npcs (NpcMapper), their skills (SkillMapper, with
    // the played client when MS2_PLAYED_CLIENT_XML is set) and their models' keys (AnimationMapper): playing the motion's
    // sequence keys in order fires each attack point of the motion at least once. Needs MS2_DATA_FOLDER (with Xml.m2d),
    // LOCALE and MS2_FEATURE_ENV as the ingest takes them: Assert.Ignore without the data pack.
    [Test]
    public void EveryNpcMotionFiresEachAttackPoint() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        List<NpcMetadata> npcs;
        Dictionary<int, StoredSkillMetadata> skills;
        Dictionary<string, AnimationMetadata> rigs;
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
            var npcMapper = new NpcMapper(reader, "en", played);
            npcMapper.Process();
            npcs = npcMapper.Results.ToList();
            var skillMapper = new SkillMapper(reader, "en", played);
            skillMapper.Process();
            skills = skillMapper.Results.GroupBy(skill => skill.Id).ToDictionary(group => group.Key, group => group.First());
            var animationMapper = new AnimationMapper(reader);
            animationMapper.Process();
            rigs = new Dictionary<string, AnimationMetadata>(StringComparer.OrdinalIgnoreCase);
            foreach (AnimationMetadata rig in animationMapper.Results) {
                rigs.TryAdd(rig.Model, rig with { Sequences = AnimationMetadata.IgnoreCase(rig.Sequences) });
            }
        } finally {
            FeatureLocaleFilter.Features = features;
        }

        var failures = new List<string>();
        var atZero = new List<string>();
        var keyless = new HashSet<(string Model, int Skill, short Level, int Motion)>();
        int motions = 0;
        int noEnd = 0;
        var seen = new HashSet<(string, int, short)>();
        foreach (NpcMetadata row in npcs) {
            if (!rigs.TryGetValue(row.Model.Name, out AnimationMetadata? rig)) {
                continue;
            }
            foreach (NpcMetadataSkill.Entry entry in row.Skill.Entries) {
                if (!seen.Add((row.Model.Name.ToLowerInvariant(), entry.Id, entry.Level))
                    || !skills.TryGetValue(entry.Id, out StoredSkillMetadata? skill)
                    || !skill.Levels.TryGetValue(entry.Level, out SkillMetadataLevel? level)) {
                    continue;
                }
                for (int m = 0; m < level.Motions.Length; m++) {
                    SkillMetadataMotion motion = level.Motions[m];
                    if (motion.AttackPoints.Count == 0
                        || !rig.Sequences.TryGetValue(motion.MotionProperty.SequenceName, out AnimationSequenceMetadata? sequence)) {
                        continue;
                    }
                    motions++;
                    if (!sequence.Keys.Exists(key => key.Name == "end")) {
                        noEnd++;
                        continue;
                    }
                    if (motion.AttackPoints.Keys.Any(point => !sequence.Keys.Exists(key => key.Name == point))) {
                        keyless.Add((row.Model.Name, entry.Id, entry.Level, m));
                    }
                    // The keys as the animation plays them (AnimationManager.HasHitKeyframe): a key at 0 s never
                    // comes, and the end key starts the next motion, so a key after it never comes either.
                    var fired = new HashSet<byte>();
                    foreach (AnimationKey key in sequence.Keys.Where(key => key.Time > 0).OrderBy(key => key.Time)) {
                        fired.UnionWith(MovementState.AttacksAtKey(motion, sequence, key.Name));
                        if (key.Name == "end") {
                            break;
                        }
                    }
                    var expected = new HashSet<byte>();
                    foreach ((string point, byte index) in motion.AttackPoints) {
                        if (index != 0xFF) {
                            expected.Add(index);
                            continue;
                        }
                        for (int i = 0; i < motion.Attacks.Length; i++) {
                            if (motion.Attacks[i].Point == point) {
                                expected.Add((byte) i);
                            }
                        }
                    }
                    expected.ExceptWith(fired);
                    // A key at 0 s is never sent (HasHitKeyframe takes keys after the last time, which starts at 0):
                    // such points are counted, not failed (open: 23 KR motions, 19 of them the 600002xx and 600003xx npcs; 3 NA).
                    if (expected.Count > 0 && expected.All(index => sequence.Keys.Exists(key => key.Name == motion.Attacks[index].Point && key.Time <= 0))) {
                        atZero.Add($"{row.Id} {entry.Id}/{entry.Level}/{m}");
                        continue;
                    }
                    if (expected.Count > 0) {
                        failures.Add($"{row.Id} {row.Model.Name} {entry.Id}/{entry.Level} motion {m} {sequence.Name}: attacks {string.Join(",", expected)} never fire; keys "
                                     + string.Join(",", sequence.Keys.Select(key => $"{key.Name}@{key.Time}")) + "; points " + string.Join(",", motion.Attacks.Select(attack => attack.Point)));
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"npc skill motions with attack points played on their model: {motions} ({noEnd} on a sequence without an end key); "
                                  + $"{keyless.Count} with a point the sequence has no key for, {keyless.Select(row => row.Skill).Distinct().Count()} skills: "
                                  + string.Join(", ", keyless.Select(row => $"{row.Skill}/{row.Level}/{row.Motion}").Distinct().Take(40)));
        TestContext.Out.WriteLine($"points keyed at 0 s only (never sent): {atZero.Count}: {string.Join(", ", atZero)}");
        Assert.That(failures, Is.Empty, string.Join("\n", failures.Take(50)));
        // Alvanos 21421218's grab, where the pack has him (not the NA pack).
        if (npcs.Any(row => row.Id == 21421218 && row.Skill.Entries.Any(entry => entry.Id == 40600128))) {
            Assert.That(keyless.Select(row => (row.Skill, row.Motion)), Does.Contain((40600128, 1)), "Alvanos' grab motion has no p0 key");
        }
    }
}
