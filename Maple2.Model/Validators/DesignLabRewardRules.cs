using Maple2.Model.Enum;

namespace Maple2.Model.Validators;

// The design lab's clear reward (our design, not retail): a small fixed payment for clearing another account's project.
// The lab rewards nothing earned in it (DesignLabRules.NoRewards: no drops, pickups, kill exp or mesos), so this is the
// only pay a lab run gives, and it comes only from the server's clear (a script's finish("clear") in a run Start began).
// The table and checks name no room, so a published project's run can use them as a party member's does.
public static class DesignLabRewardRules {
    // The payment (the D2 decision: a small fixed reward): these mesos and this exp, the same at every level, with no
    // exp row or level factor. Both amounts live here alone, so a later change is one line each.
    public const long Meso = 1000;
    public const long Exp = 10_000;

    // The shortest run that pays: a clear sooner than a minute after the start (or after the player came in) is a
    // click-through, not a game played. With one payment a character a day, a minute a day is the most a farm saves.
    public static readonly TimeSpan MinRun = TimeSpan.FromSeconds(60);

    // The character's mark of the day's payment (a character value of event 0, kept until the next local midnight,
    // the daily reset of the game's other daily counts).
    public const GameEventUserValueType DailyMark = GameEventUserValueType.DesignLabClearReward;
    public const int DailyMarkEventId = 0;

    public enum Refusal {
        None,
        // The run ended in a fail, or did not end with a clear at all.
        NotCleared,
        // The run was no project's: a script played by hand, or a console line went into it.
        NotProjectRun,
        // The project is the player's own account's.
        OwnProject,
        // The player was in the run for less than MinRun.
        TooShort,
        // The character was paid today already.
        AlreadyToday,
        // The day's mark could not be stored: nothing is paid, so a lost mark never pays twice.
        NotStored,
    }

    // Why a player gets no payment for a run's end, None when it is paid. projectAccountId: the account of the
    // project the run played; run: how long the player was in the run; paidToday: whether the day's mark is set.
    public static Refusal Check(bool cleared, bool projectRun, long projectAccountId, long playerAccountId, TimeSpan run, bool paidToday) {
        if (!cleared) {
            return Refusal.NotCleared;
        }
        if (!projectRun || projectAccountId == 0) {
            return Refusal.NotProjectRun;
        }
        if (projectAccountId == playerAccountId) {
            return Refusal.OwnProject;
        }
        if (run < MinRun) {
            return Refusal.TooShort;
        }
        return paidToday ? Refusal.AlreadyToday : Refusal.None;
    }

    // The player's time in a run: from the run's start, or from its arrival when it came in later, to the end.
    public static TimeSpan RunTime(long startMs, long arrivedMs, long endMs) => TimeSpan.FromMilliseconds(Math.Max(0, endMs - Math.Max(startMs, arrivedMs)));

    // When the day's mark runs out: the next local midnight after now.
    public static DateTime MarkEnd(DateTime now) => now.Date.AddDays(1);

    public static string Message(Refusal refusal) => refusal switch {
        Refusal.None => string.Empty,
        Refusal.NotCleared => "No clear reward: the run was not cleared.",
        Refusal.NotProjectRun => "No clear reward: only a project run started with Start pays.",
        Refusal.OwnProject => "No clear reward for a project of your own.",
        Refusal.TooShort => $"No clear reward: a run pays from {(int) MinRun.TotalSeconds} seconds on.",
        Refusal.AlreadyToday => "No clear reward: you were paid for a design lab clear today already.",
        Refusal.NotStored => "No clear reward: it could not be saved. Try again later.",
        _ => string.Empty,
    };
}
