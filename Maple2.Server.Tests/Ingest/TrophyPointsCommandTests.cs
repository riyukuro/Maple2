using System.Collections.Generic;
using System.Linq;
using Maple2.File.Ingest.TrophyPoints;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using static Maple2.File.Ingest.TrophyPoints.TrophyPointsCommand;

namespace Maple2.Server.Tests.Ingest;

// The one-time back-grant of 21210001's points the played client lists: who gets which, and the stored columns after.
public class TrophyPointsCommandTests {
    private static StoredTrophy Trophy(long owner, int rewardGrade, params (int Grade, long Time)[] grades) =>
        new(owner, grades.Length == 0 ? 0 : grades.Max(grade => grade.Grade), rewardGrade, grades.ToDictionary(grade => grade.Grade, grade => grade.Time));

    private static StoredConfig Config(long character, string? stat = null, string? skill = null) => new(character, stat, skill, "2026-12-01 00:00:00.000000");

    // 21210001's claim grade: grade 3's title.
    private static readonly IReadOnlySet<int> Claim3 = new HashSet<int> { 3 };

    // RewardGrade is the next grade the server rewards: a grade below it was already rewarded (with the pack's rows,
    // nothing at 1, 4 and 5); one at or above it is still due and the server gives it from the new rows.
    [Test]
    public void Build_GivesTheGradesTheServerAlreadyPassed() {
        StoredTrophy[] trophies = [
            Trophy(1, 6, (1, 100), (2, 100), (3, 100), (4, 100), (5, 100)),    // all three: 2 + 2 stat, 2 skill
            Trophy(2, 3, (1, 100), (2, 100), (3, 100), (4, 100)),             // grade 1 only; 4 is pending
            Trophy(3, 1, (1, 100)),                                            // grade 1 pending
            Trophy(4, 5, (1, 100), (2, 100), (3, 100), (4, 900)),             // grade 4 after the cut-off
            Trophy(5, 2, (1, 100)),                                            // no config row
            Trophy(6, 1),                                                      // nothing reached
            Trophy(7, 2, (1, 500)),                                            // reached at the cut-off second: left
        ];
        var configs = new Dictionary<long, StoredConfig> { [1] = Config(1), [2] = Config(2), [3] = Config(3), [4] = Config(4), [6] = Config(6), [7] = Config(7) };

        Result result = Build(trophies, configs, reachedBefore: null, Claim3);

        Assert.Multiple(() => {
            Assert.That(result.Grants.Select(grant => (grant.CharacterId, string.Join(",", grant.Grades), grant.Stat, grant.Skill)),
                Is.EqualTo(new[] { (1L, "1,4,5", 4, 2), (2L, "1", 2, 0), (4L, "1,4", 4, 0), (7L, "1", 2, 0) }));
            Assert.That(result.Left.Select(left => (left.OwnerId, left.Reason, string.Join(",", left.Grades))), Is.EqualTo(new[] {
                (2L, "reward-pending", "4"), (3L, "reward-pending", "1"), (5L, "no-config", "1"),
            }));
        });

        // With a cut-off, grades 4 and 5 lie behind grade 3's claim: when it came is not stored, so they are left.
        Result cut = Build(trophies, configs, reachedBefore: 500, Claim3);
        Assert.Multiple(() => {
            Assert.That(cut.Grants.Select(grant => (grant.CharacterId, string.Join(",", grant.Grades), grant.Stat, grant.Skill)),
                Is.EqualTo(new[] { (1L, "1", 2, 0), (2L, "1", 2, 0), (4L, "1", 2, 0) }));
            Assert.That(cut.Left.Select(left => (left.OwnerId, left.Reason, string.Join(",", left.Grades))), Is.EqualTo(new[] {
                (1L, "reward-time-unknown", "4,5"), (2L, "reward-pending", "4"), (3L, "reward-pending", "1"),
                (4L, "reached-after-cutoff", "4"), (5L, "no-config", "1"), (7L, "reached-after-cutoff", "1"),
            }));
        });
    }

    // The re-check's case: grades 1-5 all reached before the cut-off and every reward given (reward grade 6). The
    // player may have claimed grade 3's title after the servers started on the new rows, and then grades 4 and 5 came
    // from those rows: with a cut-off only grade 1 (nothing to claim below it) is given; without one, all three.
    [Test]
    public void Build_LeavesGradesBehindAClaimWithACutoff() {
        StoredTrophy[] trophies = [Trophy(1, 6, (1, 100), (2, 100), (3, 100), (4, 100), (5, 100))];
        var configs = new Dictionary<long, StoredConfig> { [1] = Config(1) };

        Result cut = Build(trophies, configs, reachedBefore: 500, Claim3);
        Result all = Build(trophies, configs, reachedBefore: null, Claim3);

        Assert.Multiple(() => {
            Assert.That(cut.Grants.Single().Grades, Is.EqualTo(new[] { 1 }));
            Assert.That(cut.Left.Select(left => (left.Reason, string.Join(",", left.Grades))), Is.EqualTo(new[] { ("reward-time-unknown", "4,5") }));
            Assert.That(all.Grants.Single().Grades, Is.EqualTo(new[] { 1, 4, 5 }));
            Assert.That(all.Left, Is.Empty);
            // With no claim grade below them (no item or title), a cut-off leaves nothing unknown.
            Assert.That(Build(trophies, configs, reachedBefore: 500, new HashSet<int>()).Grants.Single().Grades, Is.EqualTo(new[] { 1, 4, 5 }));
        });
    }

    // As ConfigManager.AddStatPoint and AddSkillPoint (rank 0: 21210001 grade 5's subJobLevel 0) add them, and the session
    // save stores them.
    [Test]
    public void Points_AddToTheTrophySource() {
        Assert.Multiple(() => {
            Assert.That(AddStatPoints("""{"Trophy":10,"Quest":4}""", 4), Is.EqualTo("""{"Trophy":14,"Quest":4}"""));
            Assert.That(AddStatPoints("""{"Quest":4}""", 2), Is.EqualTo("""{"Quest":4,"Trophy":2}"""));
            Assert.That(AddStatPoints("""{"Quest":4}""", 0), Is.EqualTo("""{"Quest":4}"""));
            Assert.That(AddStatPoints(null, 2), Does.Contain("\"Trophy\":2"));
            Assert.That(AddSkillPoints("""[{"Source":1,"Points":3},{"Source":1,"Rank":1,"Points":1}]""", 2),
                Is.EqualTo("""[{"Source":1,"Points":5},{"Source":1,"Rank":1,"Points":1}]"""));
            Assert.That(AddSkillPoints("""[{"Source":2,"Points":3}]""", 2), Is.EqualTo("""[{"Source":2,"Points":3},{"Source":1,"Points":2}]"""));
            // A rank 1 trophy entry (another grade's subJobLevel) is not the one grade 5 adds to.
            Assert.That(AddSkillPoints("""[{"Source":1,"Rank":1,"Points":1},{"Source":1,"Points":3}]""", 2),
                Is.EqualTo("""[{"Source":1,"Rank":1,"Points":1},{"Source":1,"Points":5}]"""));
            Assert.That(AddSkillPoints("""[{"Source":1,"Rank":1,"Points":1}]""", 2), Is.EqualTo("""[{"Source":1,"Rank":1,"Points":1},{"Source":1,"Points":2}]"""));
            Assert.That(AddSkillPoints(null, 2), Is.EqualTo("""[{"Source":1,"Points":2}]"""));
            Assert.That(AddSkillPoints("[]", 0), Is.EqualTo("[]"));
        });
    }

    private static AchievementMetadata Metadata(bool accountWide, AchievementMetadataReward? grade5) {
        var grades = new Dictionary<int, AchievementMetadataGrade>();
        for (int grade = 1; grade <= 5; grade++) {
            AchievementMetadataReward? reward = grade switch {
                1 or 4 => new AchievementMetadataReward(AchievementRewardType.statpoint, 0, 2, 1),
                5 => grade5,
                _ => null,
            };
            grades[grade] = new AchievementMetadataGrade(grade, new ConditionMetadata(ConditionType.npc, 1000, null, null), reward);
        }
        return new AchievementMetadata(TrophyId, "", accountWide, AchievementCategory.Combat, [], grades);
    }

    [Test]
    public void ClaimGrades_AreTheItemAndTitleGrades() {
        AchievementMetadata trophy = Metadata(false, new AchievementMetadataReward(AchievementRewardType.skillpoint, 0, 2, 1));
        var grades = trophy.Grades.ToDictionary(entry => entry.Key, entry => entry.Value);
        grades[2] = grades[2] with { Reward = new AchievementMetadataReward(AchievementRewardType.item, 1, 1, 1) };
        grades[3] = grades[3] with { Reward = new AchievementMetadataReward(AchievementRewardType.title, 1, 1, 1) };
        Assert.That(ClaimGrades(trophy with { Grades = grades }).Order(), Is.EqualTo(new[] { 2, 3 }));
        Assert.That(ClaimGrades(trophy), Is.Empty);
    }

    // Only a data database with the played client's rows gives anything back.
    [Test]
    public void DataMismatch_NeedsThePlayedClientsRewards() {
        var skill = new AchievementMetadataReward(AchievementRewardType.skillpoint, 0, 2, 1);
        Assert.Multiple(() => {
            Assert.That(DataMismatch(Metadata(false, skill)), Is.Null);
            Assert.That(DataMismatch(null), Does.Contain("no trophy"));
            Assert.That(DataMismatch(Metadata(true, skill)), Does.Contain("account-wide"));
            Assert.That(DataMismatch(Metadata(false, null)), Does.Contain("grade 5 gives no reward"));
            Assert.That(DataMismatch(Metadata(false, skill with { SubJobLevel = 1 })), Does.Contain("grade 5"));
        });
    }
}
