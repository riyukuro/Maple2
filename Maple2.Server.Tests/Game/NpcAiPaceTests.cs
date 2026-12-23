using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// Npcs that name an AI file of the server pack, on a tree of that file's shape: a pick by the npc's own probs, the skill
// when the target is in its reach, and the file's stand under the skill node.
public class NpcAiPaceTests : NpcCastFixture {
    // The npc's skill coolDown is not waited out: the next cast comes when the stand of the file is over.
    [TestCase(0)]
    [TestCase(3000)]
    [TestCase(10_000)]
    public void TheCoolDownIsNotWaitedOut(int coolDown) {
        List<(long Tick, int Skill, float Distance)> casts = Fight(20_000, coolDown, (1f, 500));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(5).And.All.InRange(1500, 1700));
    }

    // Five npcs of retail runs with the length of their casts there and the stands of their AI files: from one cast's start
    // to the next one's it takes the recorded median (seconds; 0 for a skill without enough casts), give or take 0.15 s.
    // Each has a coolDown in the server pack that another pace would follow from.
    [TestCase(3000, new[] { 1.64f, 2.29f }, new[] { 1000, 500 }, new[] { 0, 2.81 }, TestName = "ThePaceIsTheRecordedOne(24000802, a boss, 12 casts)")]
    [TestCase(2000, new[] { 0.70f }, new[] { 1000 }, new[] { 1.80 }, TestName = "ThePaceIsTheRecordedOne(29000289, 662 casts)")]
    [TestCase(3000, new[] { 0.70f }, new[] { 3500 }, new[] { 4.27 }, TestName = "ThePaceIsTheRecordedOne(29000233, 1888 casts)")]
    [TestCase(4000, new[] { 1.91f }, new[] { 100 }, new[] { 2.01 }, TestName = "ThePaceIsTheRecordedOne(32001801, 106 casts)")]
    [TestCase(5000, new[] { 1.51f, 2.91f }, new[] { 1000, 500 }, new[] { 2.61, 3.44 }, TestName = "ThePaceIsTheRecordedOne(24000216, 262 and 234 casts)")]
    public void ThePaceIsTheRecordedOne(int coolDown, float[] motions, int[] stands, double[] recorded) {
        List<(long Tick, int Skill, float Distance)> casts = Fight(120_000, coolDown, motions.Zip(stands).ToArray());
        for (int i = 0; i < recorded.Length; i++) {
            if (recorded[i] > 0) {
                Assert.That(Median(Gaps(casts, i + 1)) / 1000.0, Is.EqualTo(recorded[i]).Within(0.15), $"skill {i + 1}");
            }
        }
    }

    // A skill whose motion the model lacks, on a node with no stand: the coolDown is its only pace, also when the node has
    // a cooltime (a node directly under battle runs without a look at it). With a stand under the node, the stand is.
    [TestCase(1000, 0, 0, 1000)]
    [TestCase(3000, 0, 0, 3000)]
    [TestCase(3000, 500, 0, 500)]
    [TestCase(3000, 0, 700, 3000)]
    public void ACastWithoutMotionOrPaceKeepsTheCoolDown(int coolDown, int stand, int cooltime, int gap) {
        CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill([new NpcMetadataSkill.Entry(1, 1, 100)], coolDown)) with { AiPath = "AI_Named.xml" };
        CasterTrees = [new AiMetadata("AI_Named.xml", [], [
            new SkillNode("skill", stand > 0 ? [Standby(stand)] : [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, cooltime, 0, false),
        ], [], [])];
        StartCaster(["Idle_A"], Skill(1, ("Attack_01_A", "")));
        var ticks = new List<long>();
        for (long tick = 1_000_050; tick <= 1_020_000; tick += 50) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Update(tick);
            if (Sent(SendOp.SkillUse, out _) > 0) {
                ticks.Add(tick);
            }
        }
        Assert.That(ticks, Has.Count.GreaterThan(4));
        Assert.That(ticks.Zip(ticks.Skip(1), (a, b) => b - a), Is.All.InRange(gap, gap + 200));
    }

    // A skill node's cooltime runs from the end of its cast: the next one comes the cooltime and the cast after the last
    // one's start, as recorded (the shortest recorded gap, give or take a stand of the file). The stands under the node
    // run inside the cooltime.
    [TestCase(6000, 2.27f, 0, 8.25, TestName = "TheCooltimeRunsFromTheEndOfTheCast(29000315, 80 gaps)")]
    [TestCase(5000, 1.33f, 0, 6.34, TestName = "TheCooltimeRunsFromTheEndOfTheCast(21420312, 11 gaps)")]
    [TestCase(4500, 2.00f, 500, 6.60, TestName = "TheCooltimeRunsFromTheEndOfTheCast(21502218, 16 gaps)")]
    [TestCase(4000, 2.43f, 1500, 6.51, TestName = "TheCooltimeRunsFromTheEndOfTheCast(22000042, 2 gaps)")]
    public void TheCooltimeRunsFromTheEndOfTheCast(int cooltime, float motion, int stand, double recorded) {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [motion],
            new SkillNode("skill", stand > 0 ? [Standby(stand)] : [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, cooltime, 0, false));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(4));
        Assert.That(Gaps(casts, 1).Select(gap => gap / 1000.0), Is.All.EqualTo(recorded).Within(0.25));
    }

    // A skill node's limit does not cut its cast: the stand under the node starts when the cast is over. Recorded:
    // 32002701's skill 2 (limit 2.5 s, a cast of 3.13 s, a stand of 0.5 s), seen to its end at 3.12 s both times.
    [TestCase(3.717, TestName = "TheLimitOfASkillNodeDoesNotCutTheCast(32002701, the first gap)")]
    [TestCase(3.839, TestName = "TheLimitOfASkillNodeDoesNotCutTheCast(32002701, the second gap)")]
    public void TheLimitOfASkillNodeDoesNotCutTheCast(double recorded) {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [3.125f],
            new SkillNode("skill", [Standby(500)], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 2500, false));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(4));
        Assert.That(Gaps(casts, 1).Select(gap => gap / 1000.0), Is.All.EqualTo(recorded).Within(0.15));
    }

    // A standby node's cooltime runs from the end of its stand, and the skill under it runs inside the cooltime.
    [Test]
    public void TheCooltimeOfAStandRunsFromItsEnd() {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [1.37f], new StandbyNode("standby", [
            new SkillNode("skill", [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
        ], 1500, 100, "", Vector3.Zero, 1, 0, 5000, false));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(4));
        Assert.That(Gaps(casts, 1).Select(gap => gap / 1000.0), Is.All.EqualTo(6.5).Within(0.25));
    }

    // A stand with limit 0 is over at once: the skill under it is cast, and its cooltime runs from there (the treasure map
    // monsters, 24003330: a stand with limit 0 and a cooltime, the skills under it).
    [Test]
    public void AStandOfNoLengthGoesOnToTheNodesUnderIt() {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [1.37f], new StandbyNode("standby", [
            new SkillNode("skill", [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
        ], 0, 100, "", Vector3.Zero, 1, 0, 7000, false));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(4).And.All.InRange(7000, 7300));
    }

    // The same stand as the last pick of a select (the summoned golems, 21400011): the npc goes on fighting after it.
    [Test]
    public void AStandOfNoLengthDoesNotEndTheFight() {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [1f],
            new SkillNode("skill", [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 4000, 0, false), Standby(0));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(4).And.All.InRange(5000, 5300));
    }

    // A node with a cooltime and no step of its own (its skill is not on the npc) cools from its start: the cast under it
    // does not count.
    [Test]
    public void TheCooltimeOfANodeWithoutAStepRunsFromItsStart() {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [2f], new SkillNode("missing", [
            new SkillNode("skill", [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
        ], 9, 0, 100, false, Vector3.Zero, 1, 0, 0, 4000, 0, false));
        Assert.That(Gaps(casts, 1), Has.Length.GreaterThan(4));
        Assert.That(Gaps(casts, 1).Select(gap => gap / 1000.0), Is.All.EqualTo(4.1).Within(0.25));
    }

    // Two nodes of an AI file with the same values and nothing under them are two nodes: each has its own cooltime. 64 KR
    // AI files have such a pair (AI_BlackKatvan_Quest.xml: skill 2 with a cooltime of 10 s in two health phases).
    [Test]
    public void EqualNodesHaveTheirOwnCooltimes() {
        // As the tables store them.
        Entry[] nodes = Enumerable.Range(0, 2).Select(_ => JsonSerializer.Deserialize<Entry>(JsonSerializer.Serialize<Entry>(
            new SkillNode("skill", [], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 4000, 0, false), PropertyBuilderExtensions.Options), PropertyBuilderExtensions.Options)!).ToArray();
        List<(long Tick, int Skill, float Distance)> casts = FightWith(30_000, [1f],
            nodes[0], new SelectNode("select", [nodes[1], Standby(50)], [9999, 0], false));
        // One after the other, and the first one again its cooltime after its own end.
        long[] gaps = Gaps(casts, 1);
        Assert.That(gaps, Has.Length.GreaterThan(6));
        Assert.That(gaps.Where((_, i) => i % 2 == 0), Is.All.InRange(1000, 1300));
        Assert.That(gaps.Zip(gaps.Skip(1), (a, b) => a + b), Is.All.InRange(5000, 5400));
    }

    // Mason 24120001's phases: the skill that opens the phase has an initialCooltime of 30 s, and it was cast in every
    // recorded phase, 3.2 s into the fight at the earliest, with the teleport (prob 25), the skill under it (prob 40) and
    // the rest of the phase after it. Before, the whole phase was dropped while its first node cooled, and three of four
    // teleports by their roll.
    [Test]
    public void APhaseRunsWholeWhileItsFirstNodeCools() {
        var expected = new List<int> { 1, 2, 3, 4 };
        for (int round = 0; round < 20; round++) {
            CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill(expected.Select(id => new NpcMetadataSkill.Entry(id, 1, 100)).ToArray(), 0)) with {
                AiPath = "AI_Named.xml",
                Action = new NpcMetadataAction(0, 100, 400, [], 0, ""),
            };
            CasterTrees = [new AiMetadata("AI_Named.xml", [
                new HpLessCondition("hpLess", [
                    new StandbyNode("standby", [
                        new SkillNode("skill", [
                            new TeleportNode("teleport", [
                                new SkillNode("skill", [Standby(500)], 2, 0, 40, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
                            ], new Vector3(150, 0, 0), 25, Vector3.Zero, 0, 0, 0, false),
                        ], 1, 0, 100, false, Vector3.Zero, 1, 0, 30_000, 0, 0, false),
                        new SkillNode("skill", [], 3, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
                        new SkillNode("skill", [], 4, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
                    ], 500, 100, "", Vector3.Zero, 1, 15, 9_999_999, true),
                ], 101),
            ], [Standby(500)], [], [])];
            SpawnAt = new Vector3(150, 0, 0);
            Assert.That(Casts(10_000, [0.5f, 0.5f, 0.5f, 0.5f]).Select(cast => cast.Skill), Is.EqualTo(expected), $"round {round}");
        }
    }

    // The form of King Slime 22090107's chains (skill 3, then the summoning skill 5 with a cooltime of 10 s and an
    // initialCooltime): it comes in every round, the first one too. His own recorded rounds of one chain are 10.1 and
    // 10.7 s apart, so they do not tell; Mason's phases and the Steamspheres do (AiState.Process).
    [Test]
    public void ANodeAfterAnotherRunsInEveryRound() {
        List<(long Tick, int Skill, float Distance)> casts = FightWith(60_000, [1f, 1f],
            new SkillNode("skill", [
                new SkillNode("skill", [Standby(500)], 2, 0, 100, false, Vector3.Zero, 1, 0, 1, 10_000, 0, false),
            ], 1, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false));
        Assert.That(casts, Has.Count.GreaterThan(40));
        Assert.That(casts.Select(cast => cast.Skill).Take(40), Is.EqualTo(Enumerable.Range(0, 40).Select(i => i % 2 + 1)));
    }

    // The casts of an npc whose tree picks the node whenever its cooltime is over and else the rest (a stand of 50 ms).
    private List<(long Tick, int Skill, float Distance)> FightWith(int milliseconds, float[] motions, Entry node, Entry? rest = null) {
        int[] ids = Enumerable.Range(1, motions.Length).ToArray();
        CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill(ids.Select(id => new NpcMetadataSkill.Entry(id, 1, 100)).ToArray(), 0)) with {
            AiPath = "AI_Named.xml",
            Action = new NpcMetadataAction(0, 100, 400, [], 0, ""),
        };
        CasterTrees = [new AiMetadata("AI_Named.xml", [], [new SelectNode("select", [node, rest ?? Standby(50)], [9999, 0], false)], [], [])];
        SpawnAt = new Vector3(150, 0, 0);
        return Casts(milliseconds, motions);
    }

    // The casts of an npc in a fight of so many milliseconds; it has a skill for each motion length, with the stand after it.
    private List<(long Tick, int Skill, float Distance)> Fight(int milliseconds, int coolDown, params (float Motion, int Stand)[] skills) {
        int[] ids = Enumerable.Range(1, skills.Length).ToArray();
        CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill(ids.Select(id => new NpcMetadataSkill.Entry(id, 1, 100 / ids.Length)).ToArray(), coolDown)) with {
            AiPath = "AI_Named.xml",
            Action = new NpcMetadataAction(0, 100, 400, [], 0, ""),
        };
        Entry[] picks = ids.Select(id => (Entry) new ConditionsNode("conditions", [], [
            new SkillRangeCondition("skillRange", [
                new SkillNode("skill", [Standby(skills[id - 1].Stand)], id, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false),
            ], id, 0, false),
            new TrueCondition("true", [Standby(100)]),
        ], 0, 0, false)).ToArray();
        CasterTrees = [new AiMetadata("AI_Named.xml", [], [new SelectNode("select", picks, ids.Select(_ => 100).ToArray(), true)], [], [])];
        // The target is in reach from the start, as in the clean pairs the recorded times come from.
        SpawnAt = new Vector3(150, 0, 0);
        return Casts(milliseconds, skills.Select(skill => skill.Motion).ToArray());
    }

    private List<(long Tick, int Skill, float Distance)> Casts(int milliseconds, float[] motions) {
        int[] ids = Enumerable.Range(1, motions.Length).ToArray();
        Dictionary<string, (string, float)[]> sequences = new[] { "Idle_A", "Attack_Idle_A", "Walk_A", "Run_A" }.ToDictionary(name => name, _ => new[] { ("end", 1f) });
        foreach (int id in ids) {
            sequences.Add($"Attack_0{id}_A", [("end", motions[id - 1])]);
        }
        StartCaster(sequences.Keys.ToArray(), sequences, ids.Select(id => Skill(id, ($"Attack_0{id}_A", "Hit"))).ToArray());
        List<(long Tick, int Skill, float Distance)> casts = CastsOf(milliseconds);
        Assert.That(test.Errors, Is.Empty);
        return casts;
    }

    private static StandbyNode Standby(int limit) => new("standby", [], limit, 100, "", Vector3.Zero, 1, 0, 0, false);
}
