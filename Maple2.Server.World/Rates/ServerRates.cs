using System.Globalization;
using Maple2.Server.Core.Rates;
using Serilog;

namespace Maple2.Server.World.Rates;

/// <summary>
/// The rates of the server: how much experience, how many mesos and how many drops, in times the tables' amounts. One
/// lasting set, and at most one event with a start and an end that stands in for it while it runs. The World keeps
/// them, in one server-info row that exists only while they are not all 1x; its clock starts and ends the event. Every
/// way to change them (the GM rates command, the client's window) is a call of WorldServer.Rates.
/// </summary>
public sealed class ServerRates : IDisposable {
    public static readonly TimeSpan FURTHEST = TimeSpan.FromDays(366);
    // No timer runs longer: it counts the time that passes, not the clock, which may be set while an event is planned. A
    // step that finds neither the start nor the end reads the clock and nothing else.
    private static readonly TimeSpan STEP = TimeSpan.FromMinutes(1);

    private readonly object mutex = new();
    private readonly IRatesStore store;
    private readonly TimeProvider clock;
    private readonly ILogger logger = Log.ForContext<ServerRates>();
    private RatePlan plan = RatePlan.One;
    private ITimer? timer;
    private bool disposed;

    /// <summary>The event started (true) or ended (false), by the clock. Called outside the lock.</summary>
    public event Action<RatePlan, bool>? Turned;

    public ServerRates(IRatesStore store, TimeProvider? clock = null) {
        this.store = store;
        this.clock = clock ?? TimeProvider.System;
        try {
            string? row = store.Load();
            if (row != null) {
                if (Read(row) is { } stored) {
                    plan = stored;
                } else {
                    logger.Error("The stored rates are not understood, every rate is 1x: {Row}", row);
                }
            }
        } catch (Exception ex) {
            logger.Error(ex, "The stored rates cannot be read: every rate is 1x");
        }
        lock (mutex) {
            if (plan.Event is { } planned && Now >= planned.End) {
                plan = plan with { Event = null };
                Keep();
            }
            Arm(Now);
        }
    }

    public DateTimeOffset Now => clock.GetUtcNow();

    public RatePlan Plan {
        get {
            lock (mutex) {
                return plan;
            }
        }
    }

    /// <summary>What is wrong with rates as asked for; null when nothing is.</summary>
    public static string? Problem(RateSet rates) {
        foreach ((string name, int value, int max) in new[] {
            ("monster exp", rates.KillExp, RateSet.MAX),
            ("quest exp", rates.QuestExp, RateSet.MAX),
            ("meso", rates.Meso, RateSet.MAX),
            ("drop", rates.Drop, RateSet.MAX_DROP),
        }) {
            if (value != 0 && (value < RateSet.MIN || value > max)) {
                return $"The {name} rate is {RateSet.Times(RateSet.MIN)} to {RateSet.Times(max)}.";
            }
        }
        return null;
    }

    /// <summary>Sets the lasting rates; a rate of 0 stays as it is.</summary>
    public (RatePlan Plan, string? Problem, bool Stored) SetAlways(RateSet rates) {
        lock (mutex) {
            if (Problem(rates) is { } problem) {
                return (plan, problem, true);
            }
            return Change(plan with { Always = rates.Over(plan.Always) });
        }
    }

    /// <summary>Plans the event, in the place of one that is planned or runs; a rate of 0 is the lasting one. Without a
    /// start it runs at once.</summary>
    public (RatePlan Plan, string? Problem, bool Stored) SetEvent(RateSet rates, long start, long end) {
        lock (mutex) {
            DateTimeOffset now = Now;
            string? problem = Problem(rates);
            long first = start == 0 ? now.ToUnixTimeSeconds() : start;
            long last = (now + FURTHEST).ToUnixTimeSeconds();
            if (problem == null && rates == default) {
                problem = "The event needs a rate.";
            } else if (problem == null && end <= now.ToUnixTimeSeconds()) {
                problem = "The event's end has passed.";
            } else if (problem == null && end <= first) {
                problem = "The event ends before it starts.";
            } else if (problem == null && (first < 0 || first > last || end > last)) {
                problem = $"The event lies within {FURTHEST.Days} days from now.";
            }
            if (problem != null) {
                return (plan, problem, true);
            }
            return Change(plan with {
                Event = new RateEvent(rates.Over(plan.Always), DateTimeOffset.FromUnixTimeSeconds(first), DateTimeOffset.FromUnixTimeSeconds(end)),
            });
        }
    }

    public (RatePlan Plan, string? Problem, bool Stored) EndEvent() {
        lock (mutex) {
            return Change(plan with { Event = null });
        }
    }

    public (RatePlan Plan, string? Problem, bool Stored) Clear() {
        lock (mutex) {
            return Change(RatePlan.One);
        }
    }

    private (RatePlan Plan, string? Problem, bool Stored) Change(RatePlan to) {
        if (to == plan) {
            return (plan, null, true);
        }
        plan = to;
        bool stored = Keep();
        Arm(Now);
        return (plan, null, stored);
    }

    private bool Keep() {
        try {
            store.Store(Row(plan));
            return true;
        } catch (Exception ex) {
            logger.Error(ex, "The rates are not stored: they are lost when the World stops");
            return false;
        }
    }

    // The event's start, then its end, as seen at one moment: a second look at the clock may find a start that the first
    // one did not, and nobody would be told of it.
    private void Arm(DateTimeOffset now) {
        timer?.Dispose();
        timer = null;
        if (disposed || plan.Event is not { } planned) {
            return;
        }
        TimeSpan wait = (now < planned.Start ? planned.Start : planned.End) - now;
        timer = clock.CreateTimer(_ => Tick(), null, wait < TimeSpan.Zero ? TimeSpan.Zero : wait > STEP ? STEP : wait, Timeout.InfiniteTimeSpan);
        running = now >= planned.Start;
    }

    // Whether the event ran when the timer was set.
    private bool running;

    private void Tick() {
        RatePlan turned;
        bool started;
        lock (mutex) {
            if (disposed || plan.Event is not { } planned) {
                return;
            }
            DateTimeOffset now = Now;
            bool ended = now >= planned.End;
            started = !running && !ended && now >= planned.Start;
            if (ended) {
                plan = plan with { Event = null };
                Keep();
            }
            Arm(now);
            if (!ended && !started) {
                return;
            }
            turned = plan;
        }
        try {
            Turned?.Invoke(turned, started);
        } catch (Exception ex) {
            logger.Error(ex, "The rates' event at its time");
        }
    }

    // The row says everything; none while every rate is 1x.
    internal static string? Row(RatePlan plan) {
        if (plan.IsOne) {
            return null;
        }
        string row = Text(plan.Always);
        return plan.Event is not { } planned ? row
            : string.Create(CultureInfo.InvariantCulture, $"{row};{Text(planned.Rates)};{planned.Start.ToUnixTimeSeconds()};{planned.End.ToUnixTimeSeconds()}");
    }

    private static string Text(RateSet rates) => string.Create(CultureInfo.InvariantCulture, $"{rates.KillExp},{rates.QuestExp},{rates.Meso},{rates.Drop}");

    internal static RatePlan? Read(string row) {
        string[] parts = row.Split(';');
        if (parts.Length is not (1 or 4) || Rates(parts[0]) is not { } always) {
            return null;
        }
        if (parts.Length == 1) {
            return new RatePlan(always, null);
        }
        if (Rates(parts[1]) is not { } rates || Time(parts[2]) is not { } start || Time(parts[3]) is not { } end || end <= start) {
            return null;
        }
        return new RatePlan(always, new RateEvent(rates, start, end));
    }

    private static RateSet? Rates(string text) {
        string[] parts = text.Split(',');
        var values = new int[4];
        if (parts.Length != values.Length) {
            return null;
        }
        for (int i = 0; i < values.Length; i++) {
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out values[i]) || values[i] == 0) {
                return null;
            }
        }
        var rates = new RateSet(values[0], values[1], values[2], values[3]);
        return Problem(rates) == null ? rates : null;
    }

    private static DateTimeOffset? Time(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds) && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;

    public void Dispose() {
        lock (mutex) {
            disposed = true;
            timer?.Dispose();
            timer = null;
        }
    }
}
