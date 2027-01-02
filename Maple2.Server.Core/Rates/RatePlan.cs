using System.Globalization;

namespace Maple2.Server.Core.Rates;

/// <summary>The rates of the server in percent: 100 is the amount of the tables, untouched.</summary>
public readonly record struct RateSet(int KillExp, int QuestExp, int Meso, int Drop) {
    public const int ONE = 100;
    public const int MIN = 10;
    public const int MAX = 10000;
    // The boxes of a monster are rolled once for each whole time.
    public const int MAX_DROP = 1000;

    public static readonly RateSet One = new(ONE, ONE, ONE, ONE);

    public bool IsOne => this == One;

    /// <summary>These rates with those of other where this one names none (0).</summary>
    public RateSet Over(RateSet other) => new(
        KillExp == 0 ? other.KillExp : KillExp,
        QuestExp == 0 ? other.QuestExp : QuestExp,
        Meso == 0 ? other.Meso : Meso,
        Drop == 0 ? other.Drop : Drop);

    /// <summary>An amount at a rate. At 100 it is the amount; a reward stays one (at least 1), and a debt is not one.</summary>
    public static long Apply(long amount, int percent) {
        if (percent == ONE || amount <= 0) {
            return amount;
        }
        return (long) Int128.Clamp((Int128) amount * percent / ONE, 1, long.MaxValue);
    }

    public static int Apply(int amount, int percent) => (int) Math.Min(int.MaxValue, Apply((long) amount, percent));

    /// <summary>A factor at a rate; at 100 the factor, to the last bit.</summary>
    public static double Apply(double factor, int percent) => percent == ONE ? factor : factor * percent / ONE;

    /// <summary>
    /// What a monster's box gives at a drop rate: it is rolled once for each whole time and once more by the chance of the rest.
    /// Its mesos have a rate of their own, so those of one roll count, whatever the drop rate. At 100 it is one roll and nothing else.
    /// </summary>
    public static IEnumerable<T> Roll<T>(int percent, Random random, Func<ICollection<T>> box, Func<T, bool> isMeso) {
        if (percent == ONE) {
            return box();
        }
        int rolls = percent / ONE;
        if (percent % ONE is > 0 and int rest && random.Next(ONE) < rest) {
            rolls++;
        }
        var kept = new List<T>();
        for (int i = 0; i < Math.Max(1, rolls); i++) {
            foreach (T item in box()) {
                if (isMeso(item) ? i == 0 : i < rolls) {
                    kept.Add(item);
                }
            }
        }
        return kept;
    }

    public static string Times(int percent) => (percent / 100m).ToString("0.##", CultureInfo.InvariantCulture) + "x";

    public override string ToString() =>
        $"monster exp {Times(KillExp)}, quest exp {Times(QuestExp)}, mesos {Times(Meso)}, drops {Times(Drop)}";
}

/// <summary>Rates from a time until another one.</summary>
public sealed record RateEvent(RateSet Rates, DateTimeOffset Start, DateTimeOffset End);

/// <summary>The lasting rates of the server, and at most one event that stands in for them while it runs.</summary>
public sealed record RatePlan(RateSet Always, RateEvent? Event) {
    public static readonly RatePlan One = new(RateSet.One, null);

    public bool IsOne => Event == null && Always.IsOne;

    public bool Runs(DateTimeOffset now) => Event != null && now >= Event.Start && now < Event.End;

    public RateSet At(DateTimeOffset now) => Runs(now) ? Event!.Rates : Always;
}

/// <summary>The rates between the World and its channels.</summary>
public static class RatesWire {
    public static RateNumbers Numbers(RateSet rates) => new() {
        KillExp = rates.KillExp,
        QuestExp = rates.QuestExp,
        Meso = rates.Meso,
        Drop = rates.Drop,
    };

    public static RateSet Set(RateNumbers? numbers) => numbers == null ? default : new RateSet(numbers.KillExp, numbers.QuestExp, numbers.Meso, numbers.Drop);

    public static RatesState State(RatePlan plan, DateTimeOffset now) {
        var state = new RatesState { Always = Numbers(plan.Always), Now = now.ToUnixTimeMilliseconds() };
        if (plan.Event is { } planned) {
            state.Event = Numbers(planned.Rates);
            state.Start = planned.Start.ToUnixTimeSeconds();
            state.End = planned.End.ToUnixTimeSeconds();
        }
        return state;
    }

    public static RatePlan Plan(RatesState? state) {
        if (state == null) {
            return RatePlan.One;
        }
        RateEvent? planned = state.Event == null ? null
            : new RateEvent(Set(state.Event), DateTimeOffset.FromUnixTimeSeconds(state.Start), DateTimeOffset.FromUnixTimeSeconds(state.End));
        return new RatePlan(Set(state.Always).Over(RateSet.One), planned);
    }
}
