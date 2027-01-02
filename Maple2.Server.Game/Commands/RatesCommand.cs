using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using System.Globalization;
using Maple2.Model.Enum;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Commands;

// The rates of the whole server (the World's ServerRates), changed while it runs: lasting ones, and an event with a start
// and an end that stands in for them. Times are the server's local time.
public class RatesCommand : GameCommand {
    private const int STATUS = 0, ALWAYS = 1, EVENT = 2, NO_EVENT = 3, CLEAR = 4;

    private readonly GameSession session;

    public RatesCommand(GameSession session) : base(AdminPermissions.Admin, "rates", "The server's rates of experience, mesos and drops.") {
        this.session = session;
        this.SetHandler<InvocationContext>(ctx => {
            if (Ask(ctx, new AdminRequest.Types.Rates { Action = STATUS }) is { } state && session.Extensions.Has(ServerExtension.ServerRates)) {
                session.Send(ServerRatesPacket.Open(RatesWire.Plan(state), DateTimeOffset.FromUnixTimeMilliseconds(state.Now), mayChange: true));
            }
        });

        var set = new Command("set", "Lasting rates; what is not named stays as it is.");
        var setRates = new RateOptions(set);
        set.SetHandler<InvocationContext>(ctx => {
            if (setRates.Read(ctx, out RateSet rates)) {
                Ask(ctx, new AdminRequest.Types.Rates { Action = ALWAYS, Numbers = RatesWire.Numbers(rates) });
            }
        });
        AddCommand(set);

        var planned = new Command("event", "Rates from a start to an end; what is not named is the lasting rate.");
        var eventRates = new RateOptions(planned);
        var start = new Option<string>(["--start", "-s"], "When it starts: \"yyyy-MM-dd HH:mm\" or HH:mm. Without it, now.");
        var end = new Option<string>(["--end", "-e"], "When it ends: \"yyyy-MM-dd HH:mm\" or HH:mm.");
        var hours = new Option<double>("--hours", "How many hours it lasts, in the place of an end.");
        planned.AddOption(start);
        planned.AddOption(end);
        planned.AddOption(hours);
        planned.SetHandler<InvocationContext>(ctx => {
            if (!eventRates.Read(ctx, out RateSet rates)) {
                return;
            }
            if (!Times(ctx.ParseResult.GetValueForOption(start), ctx.ParseResult.GetValueForOption(end), ctx.ParseResult.GetValueForOption(hours), session.ServerRates().Now,
                    out long from, out long until, out string problem)) {
                Fail(ctx, problem);
                return;
            }
            Ask(ctx, new AdminRequest.Types.Rates { Action = EVENT, Numbers = RatesWire.Numbers(rates), Start = from, End = until });
        });
        var noEvent = new Command("off", "End the event, or take a planned one back.");
        noEvent.SetHandler<InvocationContext>(ctx => Ask(ctx, new AdminRequest.Types.Rates { Action = NO_EVENT }));
        planned.AddCommand(noEvent);
        AddCommand(planned);

        var off = new Command("off", "Every rate 1x, and no event.");
        off.SetHandler<InvocationContext>(ctx => Ask(ctx, new AdminRequest.Types.Rates { Action = CLEAR }));
        AddCommand(off);
    }

    // The rates then; null when the request was refused.
    private RatesState? Ask(InvocationContext ctx, AdminRequest.Types.Rates request) {
        try {
            AdminResponse response = session.World.Admin(new AdminRequest { RequesterId = session.CharacterId, Rates = request });
            if (!string.IsNullOrEmpty(response.Message)) {
                ctx.Console.Out.WriteLine(response.Message.TrimEnd());
            }
            if (response.Error != 0) {
                ctx.ExitCode = 1;
                return null;
            }
            ctx.Console.Out.WriteLine(Describe(response.Rates));
            return response.Rates;
        } catch (Exception ex) {
            Fail(ctx, $"Error: {ex.Message}");
            return null;
        }
    }

    private static void Fail(InvocationContext ctx, string why) {
        ctx.Console.Out.WriteLine(why);
        ctx.ExitCode = 1;
    }

    internal static string Describe(RatesState? state) {
        RatePlan plan = RatesWire.Plan(state);
        string text = $"Lasting: {plan.Always}";
        if (plan.Event is { } planned) {
            string runs = plan.Runs(DateTimeOffset.FromUnixTimeMilliseconds(state!.Now)) ? "Event, running" : "Event, planned";
            text += $"\n{runs}, {Local(planned.Start)} to {Local(planned.End)}: {planned.Rates}";
        }
        return text;
    }

    private static string Local(DateTimeOffset time) => time.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>A rate as it is typed, "2", "1.5" or "1.5x", in percent; 0 when it is none.</summary>
    internal static int Percent(string text) {
        string number = text.EndsWith('x') || text.EndsWith('X') ? text[..^1] : text;
        // Four places before the point are far over the highest rate, and keep the product in an int.
        if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal times) || times >= 10000) {
            return 0;
        }
        decimal percent = times * RateSet.ONE;
        return percent == decimal.Truncate(percent) ? (int) percent : 0;
    }

    /// <summary>The event's start and end in Unix seconds (a start of 0 is now), from what was typed.</summary>
    internal static bool Times(string? start, string? end, double hours, DateTimeOffset now, out long from, out long until, out string problem) {
        from = until = 0;
        problem = string.Empty;
        DateTimeOffset first = now;
        if (!string.IsNullOrEmpty(start)) {
            if (!Time(start, now, out first)) {
                problem = $"\"{start}\" is no time: yyyy-MM-dd HH:mm or HH:mm.";
                return false;
            }
            from = first.ToUnixTimeSeconds();
        }
        if (string.IsNullOrEmpty(end) == (hours == 0)) {
            problem = "The event needs an end: --end or --hours.";
            return false;
        }
        if (string.IsNullOrEmpty(end)) {
            // Over a year is refused by the World; this only keeps the sum in range.
            if (double.IsNaN(hours) || hours <= 0 || hours > 24 * 1000) {
                problem = "The hours are more than 0.";
                return false;
            }
            until = first.AddHours(hours).ToUnixTimeSeconds();
            return true;
        }
        // An hour alone is the next one after the start.
        if (!Time(end, first, out DateTimeOffset last)) {
            problem = $"\"{end}\" is no time: yyyy-MM-dd HH:mm or HH:mm.";
            return false;
        }
        until = last.ToUnixTimeSeconds();
        return true;
    }

    private static bool Time(string text, DateTimeOffset after, out DateTimeOffset time) {
        if (TimeOnly.TryParseExact(text, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out TimeOnly hour)) {
            DateTime day = after.ToLocalTime().Date;
            time = new DateTimeOffset(day + hour.ToTimeSpan());
            if (time <= after) {
                time = new DateTimeOffset(day.AddDays(1) + hour.ToTimeSpan());
            }
            return true;
        }
        bool read = DateTime.TryParseExact(text, ["yyyy-MM-dd HH:mm", "yyyy-MM-ddTHH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime local);
        time = read ? new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Local)) : default;
        return read;
    }

    private sealed class RateOptions {
        private readonly Option<string> all = new(["--all", "-a"], "Every rate, as 2, 1.5 or 1.5x.");
        private readonly Option<string> kill = new(["--kill", "-k"], "Experience of monsters.");
        private readonly Option<string> quest = new(["--quest", "-q"], "Experience of quests.");
        private readonly Option<string> meso = new(["--meso", "-m"], "Mesos of monsters and quests.");
        private readonly Option<string> drop = new(["--drop", "-d"], "Items of monsters.");

        public RateOptions(Command command) {
            foreach (Option<string> option in new[] { all, kill, quest, meso, drop }) {
                command.AddOption(option);
            }
        }

        // Says what is wrong itself.
        public bool Read(InvocationContext ctx, out RateSet rates) {
            rates = default;
            if (!One(ctx, all, out int every) || !One(ctx, kill, out int killExp) || !One(ctx, quest, out int questExp) || !One(ctx, meso, out int mesos) ||
                !One(ctx, drop, out int drops)) {
                return false;
            }
            rates = new RateSet(killExp, questExp, mesos, drops).Over(new RateSet(every, every, every, every));
            if (rates == default) {
                Fail(ctx, "No rate is named: --all, --kill, --quest, --meso or --drop.");
                return false;
            }
            return true;
        }

        private static bool One(InvocationContext ctx, Option<string> option, out int percent) {
            string? text = ctx.ParseResult.GetValueForOption(option);
            percent = text == null ? 0 : Percent(text);
            if (text == null || percent != 0) {
                return true;
            }
            Fail(ctx, $"\"{text}\" is no rate: 2, 1.5 or 1.5x, with two places at most.");
            return false;
        }
    }
}
