using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Model.Game.Pvp;

// A character's rank duel standing: the PvP season it belongs to, the rating and the best rating, the valor
// tokens won this week, and the season's wins and losses by the opponent's job code. Pvp 22 carries the first four
// (CPvpRankDuelComponent::OnMessage 0x16: league, rating, best, weekly), Pvp 23 the job rows (0x17).
public sealed class RankDuelRecord {
    // The client's start value (CPvpRankDuelComponent::Reset, RefreshLeague).
    public const int StartRating = 1000;

    public int Season { get; set; }
    public int Rating { get; set; } = StartRating;
    // The character's best rating of all seasons: 0 until its first result, then at least the start value. KMS2
    // and GMS2 sent it that way in Pvp 22 at login: 0 for characters with no match, 1000 for some that had played
    // (never a value between), and one character's best the same in every later season while its rating was 1000.
    public int BestRating { get; set; }
    public int WeeklyReward { get; set; }
    public Dictionary<int, RankDuelJobRecord> Jobs { get; init; } = [];

    // A record of another season starts over, as the client's RefreshLeague shows it: the rating at the start
    // value, no job rows. The best rating stays (see BestRating); the weekly tokens keep their own (weekly) reset.
    public bool StartSeason(int season) {
        if (Season == season) {
            return false;
        }
        Season = season;
        Rating = StartRating;
        Jobs.Clear();
        return true;
    }
}

public sealed class RankDuelJobRecord {
    public int Wins { get; set; }
    public int Losses { get; set; }
}

// What one duelist's result did to its record.
public readonly record struct RankDuelChange(int Rating, int RatingChange, int Reward);

public static class RankDuelRules {
    // The grade a rating has (CRankingArenaDataTable::GetGradeOfRating): the highest grade whose gradeRating is at
    // most the rating, grade 1 below grade 1's.
    public static RankDuelGradeTable.Grade? GradeOf(RankDuelGradeTable table, int rating) {
        RankDuelGradeTable.Grade? found = null;
        foreach (RankDuelGradeTable.Grade grade in table.Grades.Values.OrderBy(grade => grade.Id)) {
            if (grade.GradeRating > rating) {
                break;
            }
            found = grade;
        }
        return found ?? table.Grades.Values.OrderBy(grade => grade.Id).FirstOrDefault();
    }

    // The current PvP season as the client finds it (CSeasonDataTable::Refresh): the season whose start is at or
    // before now and whose end is after it; 0 when none is. The client moves on from its season only once now is
    // past the end (now > end), so at the end's own second it still holds the ending season: the earlier season
    // whose span holds now with its end included wins.
    public static int SeasonAt(IReadOnlyDictionary<int, SeasonDataTable.Entry> seasons, DateTime now) {
        foreach (SeasonDataTable.Entry season in seasons.Values.OrderBy(season => season.StartTime)) {
            if (now >= season.StartTime && now <= season.EndTime) {
                return season.Id;
            }
        }
        return 0;
    }

    // A win or a loss against an opponent of opponentJob. The rating moves by the duelist's own grade's
    // winnerRating or loserRating; the valor tokens are the grade's winnerReward or loserReward, as far as the
    // grade's weeklyRewardMax leaves room this week (the dialog's gauge, UIRankPvPDialog::UpdateOwnRecord).
    // Chosen here: the rating does not go below 0; a duelist who left or never came gets the rating change but no
    // tokens (rewarded = false). A running RankDuelReward event (eventRate, 1/10000) raises the grade's reward by
    // reward * rate / 10000 before the week's room is taken, so the gauge holds.
    public static RankDuelChange Apply(RankDuelRecord record, RankDuelGradeTable table, bool won, int opponentJob, bool rewarded,
                                       int eventRate = 0) {
        RankDuelGradeTable.Grade? grade = GradeOf(table, record.Rating);
        int change = grade == null ? 0 : won ? grade.WinnerRating : grade.LoserRating;
        int rating = Math.Max(0, record.Rating + change);
        change = rating - record.Rating;
        record.Rating = rating;
        record.BestRating = Math.Max(record.BestRating, Math.Max(RankDuelRecord.StartRating, rating));

        int reward = 0;
        if (rewarded && grade != null) {
            int room = Math.Max(0, grade.WeeklyRewardMax - record.WeeklyReward);
            long gain = won ? grade.WinnerReward : grade.LoserReward;
            gain += EventSaleRules.EventBonus(gain, eventRate);
            reward = (int) Math.Min(gain, room);
            record.WeeklyReward += reward;
        }

        if (!record.Jobs.TryGetValue(opponentJob, out RankDuelJobRecord? job)) {
            record.Jobs[opponentJob] = job = new RankDuelJobRecord();
        }
        if (won) {
            job.Wins++;
        } else {
            job.Losses++;
        }
        return new RankDuelChange(rating, change, reward);
    }

    // The extra valor tokens of the honor token special attribute (s_item_opt_sa_improve_honor_token, 107), as a
    // share of the result's reward, in the attribute's thousandths (50 = +5%). The client only names it in item tooltips.
    // Chosen here: it is paid apart from the reward, beyond the week's gauge as the type 11 special effect's extra,
    // rounded down in integer math (100 at 290 gives 29); a rate below 0 gives none.
    public static int HonorTokenExtra(int reward, long rate) {
        return reward <= 0 || rate <= 0 ? 0 : (int) ((long) reward * rate / 1000);
    }

    // The widening window of the queue: the gap allowed after waiting waitedMs, from the server constants
    // rankDuelPvpMatchingMinGap and rankDuelPvpMatchingTime (seconds). Chosen here (the constants are not
    // explained by the client): the gap starts at minGap and grows by minGap every matchingTime seconds; with no
    // constants every gap is allowed.
    public static long AllowedGap(long waitedMs, int matchingTimeSeconds, int minGap) {
        if (minGap <= 0) {
            return long.MaxValue;
        }
        long steps = matchingTimeSeconds <= 0 ? 0 : Math.Max(0, waitedMs) / (matchingTimeSeconds * 1000L);
        return minGap * (1 + steps);
    }
}
