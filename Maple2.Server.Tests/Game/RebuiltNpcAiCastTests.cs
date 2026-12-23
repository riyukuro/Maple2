using System.Collections.Generic;
using System.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Game;

// A mob on a tree the fork built (RebuiltNpcAi) fights in the field: it runs from 1000 units into its skill's reach,
// casts, stands and casts again.
public class RebuiltNpcAiCastTests : NpcCastFixture {
    [Test]
    public void AMobRunsUpAndCastsAgainAndAgain() {
        List<(long Tick, int Skill, float Distance)> casts = Fight(20_000, 0, 1f);
        Assert.That(casts, Has.Count.GreaterThan(3));
        Assert.That(casts[0].Distance, Is.LessThan(450), "it ran up before the first cast");
        // The motion is 1 s and the stand after it 1.1 s.
        Assert.That(Gaps(casts, 1), Is.All.InRange(2000, 2700));
    }

    // Three mobs of retail runs, each with the recorded length of its two casts: from one cast's start to the next one's it
    // takes what it took there (the 5th to the 95th percentile of the recorded casts of the skill), not the coolDown the
    // server pack has for the npc.
    [TestCase(3000, 1.31f, 2230, 3090, 1.43f, 1950, 2150, TestName = "ThePaceIsTheRecordedOne(21000436, 28 and 6 casts)")]
    [TestCase(5000, 1.52f, 2510, 5000, 2.91f, 3320, 4000, TestName = "ThePaceIsTheRecordedOne(21090102, 17 and 31 casts)")]
    [TestCase(3000, 1.51f, 2490, 3820, 3.32f, 3650, 5640, TestName = "ThePaceIsTheRecordedOne(21000082, 84 and 24 casts)")]
    public void ThePaceIsTheRecordedOne(int coolDown, float first, int firstLow, int firstHigh, float second, int secondLow, int secondHigh) {
        // Ten minutes: the second skill is picked 3 times in 10, and two minutes sometimes had fewer casts of it than a median needs.
        List<(long Tick, int Skill, float Distance)> casts = Fight(600_000, coolDown, first, second);
        Assert.That(Median(Gaps(casts, 1)), Is.InRange(firstLow, firstHigh));
        Assert.That(Median(Gaps(casts, 2)), Is.InRange(secondLow, secondHigh));
    }

    // The casts of a mob on its rebuilt tree in a fight of so many milliseconds; it has a skill for each of the motion lengths.
    private List<(long Tick, int Skill, float Distance)> Fight(int milliseconds, int coolDown, params float[] motions) {
        int[] ids = Enumerable.Range(1, motions.Length).ToArray();
        NpcMetadata mob = AiStateTests.Npc(CasterId, new NpcMetadataSkill(ids.Select(id => new NpcMetadataSkill.Entry(id, 1, 0)).ToArray(), coolDown)) with {
            AiPath = "AI_DefaultNew.xml",
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 400, [], 0, ""),
        };
        var ai = new RebuiltNpcAi(true, true, new Dictionary<int, NpcBattlePatterns.Pattern>(),
            ids.ToDictionary(id => (id, (short) 1), id => new NpcSkillShape($"Attack_0{id}_A", true)));
        CasterMetadata = ai.Apply([mob])[0];
        CasterTrees = ai.Trees.Values.ToArray();
        Dictionary<string, (string, float)[]> sequences = new[] { "Idle_A", "Attack_Idle_A", "Walk_A", "Run_A" }.ToDictionary(name => name, _ => new[] { ("end", 1f) });
        foreach (int id in ids) {
            sequences.Add($"Attack_0{id}_A", [("end", motions[id - 1])]);
        }
        StartCaster(sequences.Keys.ToArray(), sequences, ids.Select(id => Skill(id, ($"Attack_0{id}_A", ""))).ToArray());

        List<(long Tick, int Skill, float Distance)> casts = CastsOf(milliseconds);
        Assert.That(test.Errors, Is.Empty);
        return casts;
    }
}
