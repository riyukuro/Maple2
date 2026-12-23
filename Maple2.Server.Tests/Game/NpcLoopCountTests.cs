using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Tests.Ingest;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// A skill motion's loopCount plays the motion's sequence from loopstart to loopend that many more times before it goes on
// to its end (SkillMotionData::Load, skillleveldata.cpp:1196; StateSkill::TextKeyEvent, stateskill.cpp:878), and the
// attack points in the loop hit on each pass. Retail GMS2: Red Mask 24000605's 40057011 (loopCount 5 on 0.47 s) hits six
// times, 0.4 s apart, and its next cast comes 2.53 s after it; Ishura 23000113's 50001335 hits three times in its second
// motion (loopCount 2).
[NonParallelizable]
public class NpcLoopCountTests : NpcCastFixture {
    private const int Step = 10;
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_D", "Attack_02_D", "Attack_02_E", "Magic_Wide_01_A"];

    // The sequences' own keys, as the client's anikeytext gives them.
    private static readonly Dictionary<string, (string Name, float Time)[]> Keys = new() {
        ["Magic_Wide_01_A"] = [("loopstart", 0.02f), ("p0", 0.445f), ("loopend", 0.447f), ("end", 0.4667f)],
        ["Attack_01_D"] = [("end", 1.1f)],
        ["Attack_02_D"] = [("loopstart", 0.02f), ("p0", 0.1f), ("loopend", 0.613f), ("end", 0.6333f)],
        ["Attack_02_E"] = [("move0", 0f), ("loopstart", 0.02f), ("loopend", 0.45f), ("end", 0.4667f), ("move1", 0.4667f)],
    };

    private static SkillMetadata Looped(SkillMetadata skill, params int[] counts) => skill with {
        Data = skill.Data with {
            Motions = skill.Data.Motions.Select((motion, i) => motion with {
                MotionProperty = motion.MotionProperty with { LoopCount = counts[i] },
            }).ToArray(),
        },
    };

    private record Played(long Length, List<long> Hits, List<float> Moved);

    // Plays the cast to its end, the player in the box: its length and the time of each hit, in ms.
    private Played Play(int skill, IReadOnlyDictionary<string, (string Name, float Time)[]> keys, SkillMetadata data, int step = Step) {
        StartCaster(Rig, keys, data);
        Vector3 start = npc.Position;
        NpcTask task = Cast(skill);
        test.Session.Player.Position = new Vector3(950, 0, 0);
        test.TakeSent();

        long from = Field.FieldTick;
        var hits = new List<long>();
        var moved = new List<float>();
        for (int elapsed = 0; elapsed <= 10_000; elapsed += step) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, from + elapsed);
            npc.Animation.Update(from + elapsed);
            npc.MovementState.Update(from + elapsed);
            hits.AddRange(Enumerable.Repeat((long) elapsed, Sent(SendOp.SkillDamage, out _)));
            moved.Add(Vector3.Distance(npc.Position, start));
            if (task.IsDone) {
                return new Played(elapsed, hits, moved);
            }
        }
        Assert.Fail("the cast did not end");
        return null!;
    }

    // 40057011: one pass of 0.467 s and five more of 0.427 s, a hit in each.
    [TestCase(0, 467, 1)]
    [TestCase(1, 894, 2)]
    [TestCase(5, 2602, 6)]
    public void LoopCount_RepeatsTheLoopAndItsHits(int count, int length, int hits) {
        Played cast = Play(40057011, Keys, Looped(Skill(40057011, ("Magic_Wide_01_A", "p0")), count));

        Assert.Multiple(() => {
            Assert.That(cast.Length, Is.EqualTo(length).Within(2 * Step));
            Assert.That(cast.Hits, Has.Count.EqualTo(hits));
            for (int i = 0; i < cast.Hits.Count; i++) {
                Assert.That(cast.Hits[i], Is.EqualTo(445 + 427 * i).Within(2 * Step), $"hit {i + 1}");
            }
        });
    }

    // Updates longer than a pass lose none of the passes or their hits.
    [Test]
    public void LoopCount_InLongUpdates() {
        Played cast = Play(40057011, Keys, Looped(Skill(40057011, ("Magic_Wide_01_A", "p0")), 5), 1000);

        Assert.Multiple(() => {
            Assert.That(cast.Length, Is.EqualTo(3000));
            Assert.That(cast.Hits, Has.Count.EqualTo(6));
        });
    }

    // The loop's time runs at the motion's sequenceSpeed.
    [Test]
    public void LoopCount_AtTheSequenceSpeed() {
        SkillMetadata skill = Looped(Skill(40057011, ("Magic_Wide_01_A", "p0")), 5);
        skill = skill with {
            Data = skill.Data with {
                Motions = skill.Data.Motions.Select(motion => motion with { MotionProperty = motion.MotionProperty with { SequenceSpeed = 0.5f } }).ToArray(),
            },
        };

        Assert.That(Play(40057011, Keys, skill).Length, Is.EqualTo(5204).Within(2 * Step));
    }

    // 50001335: the second motion, started by the first one's end key, has the loop.
    [Test]
    public void LoopCount_OfALaterMotion() {
        Played cast = Play(50001335, Keys,
            Looped(Skill(50001335, ("Attack_01_D", ""), ("Attack_02_D", "p0")), 0, 2));

        Assert.Multiple(() => {
            Assert.That(cast.Length, Is.EqualTo(1100 + 633 + 2 * 593).Within(4 * Step));
            Assert.That(cast.Hits, Has.Count.EqualTo(3));
        });
    }

    // A sequence without both loop keys has no loop to play: each pass takes 100 ms after the end key and fires the
    // motion's attacks again, keyed ones and keyless ones. Retail: 60200007 (loopCount 1, p0 0.95 s, end 1 s) hit twice
    // and was followed after 1.13 s; 70000561 (loopCount 30, no p0 key, end 0.333 s) hit 31 times in 3.4 s.
    [TestCase(0, 1000, 1)]
    [TestCase(1, 1100, 2)]
    [TestCase(5, 1500, 6)]
    public void LoopCount_WithoutLoopKeys_PassesAfterTheEndKey(int count, int length, int hits) {
        var keys = new Dictionary<string, (string Name, float Time)[]> { ["Magic_Wide_01_A"] = [("p0", 0.95f), ("end", 1f)] };
        Played cast = Play(60200007, keys, Looped(Skill(60200007, ("Magic_Wide_01_A", "p0")), count));

        Assert.Multiple(() => {
            Assert.That(cast.Length, Is.EqualTo(length).Within(2 * Step));
            Assert.That(cast.Hits, Has.Count.EqualTo(hits));
            Assert.That(cast.Hits[0], Is.EqualTo(950).Within(2 * Step));
        });
    }

    [TestCase(Step)]
    [TestCase(100)]
    [TestCase(1000)]
    public void LoopCount_WithoutLoopKeys_HitsOfAKeylessPoint(int step) {
        var keys = new Dictionary<string, (string Name, float Time)[]> { ["Idle_A"] = [("p4", 0.01f), ("p3", 0.1f), ("end", 0.3333f)] };
        Played cast = Play(70000561, keys, Looped(Skill(70000561, ("Idle_A", "p0")), 30), step);

        Assert.Multiple(() => {
            Assert.That(cast.Hits, Has.Count.EqualTo(31));
            Assert.That(cast.Length, step == 1000 ? Is.EqualTo(4000) : Is.EqualTo(3380).Within(60));
            Assert.That(cast.Hits[0], Is.EqualTo(Math.Max(step, 367)).Within(40));
        });
    }

    // The passes of a first motion come before its second one starts, and the second one has none of them.
    [Test]
    public void LoopCount_WithoutLoopKeys_ThenTheNextMotion() {
        var keys = new Dictionary<string, (string Name, float Time)[]> { ["Magic_Wide_01_A"] = [("p0", 0.2f), ("end", 0.5f)], ["Attack_01_D"] = [("end", 1.1f)] };
        Played cast = Play(50100504, keys, Looped(Skill(50100504, ("Magic_Wide_01_A", "p0"), ("Attack_01_D", "")), 3, 0));

        Assert.Multiple(() => {
            Assert.That(cast.Length, Is.EqualTo(500 + 300 + 1100).Within(4 * Step));
            Assert.That(cast.Hits, Has.Count.EqualTo(4));
        });
    }

    // The end key at the time of loopend (6 npc sequences) ends the motion on the last pass only.
    [Test]
    public void LoopCount_EndAtLoopEnd_WaitsForTheLastPass() {
        var keys = new Dictionary<string, (string Name, float Time)[]> { ["Magic_Wide_01_A"] = [("loopstart", 0.1f), ("p0", 0.3f), ("loopend", 0.5f), ("end", 0.5f)] };
        Played cast = Play(50100052, keys, Looped(Skill(50100052, ("Magic_Wide_01_A", "p0")), 2));

        Assert.Multiple(() => {
            Assert.That(cast.Length, Is.EqualTo(1300).Within(2 * Step));
            Assert.That(cast.Hits, Has.Count.EqualTo(3));
        });
    }

    // Haren 22990907's 49400004: move0 before the loop and move1 after it. The dash runs once, never back.
    [Test]
    public void LoopCount_DoesNotPullADashBack() {
        Played cast = Play(49400004, Keys, Looped(Skill(49400004, 600f, ("Attack_02_E", "")), 4));

        Assert.Multiple(() => {
            Assert.That(cast.Moved[^1], Is.EqualTo(600).Within(5));
            Assert.That(cast.Moved.Zip(cast.Moved.Skip(1), (a, b) => b - a).Min(), Is.GreaterThanOrEqualTo(-0.01f));
        });
    }

    // A cast that ends in its third pass (a stun, a hit, a death, a phase change's cancel) leaves no pass and no hit behind,
    // and the next cast starts with all of its own.
    [TestCase("stun")]
    [TestCase("cancel")]
    [TestCase("death")]
    public void LoopCount_ACastCutShort_LeavesNoPassBehind(string how) {
        StartCaster(Rig, Keys, Looped(Skill(40057011, ("Magic_Wide_01_A", "p0")), 5));
        test.Session.Player.Position = new Vector3(950, 0, 0);
        NpcTask task = Cast(40057011);
        int before = Hits(1000);
        switch (how) {
            case "stun":
                npc.MovementState.SetStunned(true);
                break;
            case "cancel":
                task.Cancel();
                break;
            default:
                typeof(Actor<Maple2.Model.Game.Npc>).GetProperty("IsDead", Any)!.SetValue(npc, true);
                break;
        }
        int after = Hits(3000);
        Assert.That((before, after), Is.EqualTo((2, 0)));
        if (how == "death") {
            return;
        }
        npc.MovementState.SetStunned(false);
        Assert.That(task.IsDone, Is.True);

        NpcTask next = Cast(40057011);
        Assert.That(Hits(4000), Is.EqualTo(6));
        Assert.That(next.IsDone, Is.True);
    }

    // The same for a cast that ends between the passes after its end key.
    [TestCase("stun")]
    [TestCase("cancel")]
    [TestCase("death")]
    public void LoopCount_WithoutLoopKeys_ACastCutShort_LeavesNoPassBehind(string how) {
        var keys = new Dictionary<string, (string Name, float Time)[]> { ["Magic_Wide_01_A"] = [("p0", 0.2f), ("end", 0.5f)] };
        StartCaster(Rig, keys, Looped(Skill(50100051, ("Magic_Wide_01_A", "p0")), 5));
        test.Session.Player.Position = new Vector3(950, 0, 0);
        NpcTask task = Cast(50100051);
        int before = Hits(750);
        switch (how) {
            case "stun":
                npc.MovementState.SetStunned(true);
                break;
            case "cancel":
                task.Cancel();
                break;
            default:
                typeof(Actor<Maple2.Model.Game.Npc>).GetProperty("IsDead", Any)!.SetValue(npc, true);
                break;
        }
        int after = Hits(3000);
        Assert.That((before, after), Is.EqualTo((3, 0)));
        if (how == "death") {
            return;
        }
        npc.MovementState.SetStunned(false);

        NpcTask next = Cast(50100051);
        Assert.That(Hits(2000), Is.EqualTo(6));
        Assert.That(next.IsDone, Is.True);
    }

    private int Hits(int milliseconds) {
        test.TakeSent();
        long from = Field.FieldTick;
        int hits = 0;
        for (int elapsed = Step; elapsed <= milliseconds; elapsed += Step) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, from + elapsed);
            if (!npc.IsDead) {
                npc.Animation.Update(from + elapsed);
                npc.MovementState.Update(from + elapsed);
            }
            hits += Sent(SendOp.SkillDamage, out _);
        }
        return hits;
    }

    // A server that has not ingested again has rows without the value: they play once, as before. A server from before the
    // value reads the new rows and passes over it.
    [Test]
    public void LoopCount_IsReadableBothWays() {
        var motion = new SkillMetadataMotionProperty("Attack_01_A", 1f, 0, true, LoopCount: 5);
        string now = JsonSerializer.Serialize(motion, PropertyBuilderExtensions.Options);
        string old = JsonSerializer.Serialize(new OldMotion("Attack_01_A", 1f, 0, true), PropertyBuilderExtensions.Options);

        Assert.Multiple(() => {
            Assert.That(now, Does.Contain("LoopCount"));
            Assert.That(JsonSerializer.Deserialize<SkillMetadataMotionProperty>(now, PropertyBuilderExtensions.Options), Is.EqualTo(motion));
            Assert.That(JsonSerializer.Deserialize<SkillMetadataMotionProperty>(old, PropertyBuilderExtensions.Options), Is.EqualTo(motion with { LoopCount = 0 }));
            Assert.That(JsonSerializer.Deserialize<OldMotion>(now, PropertyBuilderExtensions.Options), Is.EqualTo(new OldMotion("Attack_01_A", 1f, 0, true)));
        });
    }

    private record OldMotion(string SequenceName, float SequenceSpeed, float MoveDistance, bool FaceTarget);

    // The ingest stores the data pack's loopCount (SkillMapper, with the played client when MS2_PLAYED_CLIENT_XML is set).
    // Needs MS2_DATA_FOLDER, LOCALE and MS2_FEATURE_ENV as the ingest takes them: Assert.Ignore without the data pack.
    [TestCase(40057011, 0, 5)]
    [TestCase(50001335, 1, 2)]
    [TestCase(60013006, 0, 1)]
    public void TheIngestStoresLoopCount(int skill, int motion, int count) {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            StoredSkillMetadata stored = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new SkillMapper(reader, language, played)).Single(row => row.Id == skill);
            Assert.That(stored.Levels[1].Motions[motion].MotionProperty.LoopCount, Is.EqualTo(count));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
