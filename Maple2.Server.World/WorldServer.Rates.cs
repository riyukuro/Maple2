using Maple2.Server.Core.Rates;
using Maple2.Server.World.Rates;

namespace Maple2.Server.World;

// The rates of the server (ServerRates): every change, whichever way it was asked for, goes through Rates. The caller has
// checked that the requester may.
public partial class WorldServer {
    private const int STATUS = 0, ALWAYS = 1, EVENT = 2, NO_EVENT = 3, CLEAR = 4;

    private ServerRates? rates;
    // One change after the other, so that the channels are told the newest last.
    private readonly object ratesMutex = new();

    public void UseRates(ServerRates serverRates) {
        rates = serverRates;
        serverRates.Turned += RatesTurned;
    }

    public AdminResponse Rates(long requester, AdminRequest.Types.Rates request) {
        if (rates == null) {
            return new AdminResponse { Error = 1, Message = "The rates are not ready." };
        }
        lock (ratesMutex) {
            RatePlan before = rates.Plan;
            if (request.Action == STATUS) {
                return new AdminResponse { Rates = State(before) };
            }
            RateSet numbers = RatesWire.Set(request.Numbers);
            (RatePlan Plan, string? Problem, bool Stored)? done = request.Action switch {
                ALWAYS => rates.SetAlways(numbers),
                EVENT => rates.SetEvent(numbers, request.Start, request.End),
                NO_EVENT => rates.EndEvent(),
                CLEAR => rates.Clear(),
                _ => null,
            };
            if (done is not { } change) {
                return new AdminResponse { Error = 1, Message = $"Unknown rates action {request.Action}", Rates = State(before) };
            }
            if (change.Problem != null) {
                logger.Information("Rates not changed for {Requester}: {Problem}", requester, change.Problem);
                return new AdminResponse { Error = 1, Message = change.Problem, Rates = State(before) };
            }
            if (change.Plan == before) {
                return new AdminResponse { Rates = State(before) };
            }
            logger.Information("Rates changed by {Requester}: {Before} -> {After}", requester, Describe(before), Describe(change.Plan));
            string failed = Tell(State(change.Plan));
            return new AdminResponse {
                Message = change.Stored ? failed : failed + "The rates could not be stored: they are lost when the World stops.\n",
                Rates = State(change.Plan),
            };
        }
    }

    // What a channel that comes up is told: always, also that every rate is 1x, for a channel that ran on while the World
    // started again.
    public RatesState RatesReplay() => State(rates?.Plan ?? RatePlan.One);

    public bool RatesAreOne => rates?.Plan.IsOne ?? true;

    private RatesState State(RatePlan plan) => RatesWire.State(plan, rates?.Now ?? DateTimeOffset.UtcNow);

    private void RatesTurned(RatePlan _, bool started) {
        lock (ratesMutex) {
            RatePlan now = rates!.Plan;
            logger.Information("Rates: the event {Turned}: {Now}", started ? "starts" : "has ended", Describe(now));
            Tell(State(now));
        }
    }

    // The channels that did not take it, a line each.
    private string Tell(RatesState state) {
        string failed = string.Empty;
        foreach ((int channel, AdminResponse? _, Exception? error) in channelClients.AskAll((_, client) => client.Admin(new AdminRequest { RatesState = state }))) {
            if (error != null) {
                logger.Error(error, "Channel {Channel} not told of the rates", channel);
                failed += $"Channel {channel} was not told.\n";
            }
        }
        return failed;
    }

    private static string Describe(RatePlan plan) =>
        plan.Event is not { } planned ? plan.Always.ToString() : $"{plan.Always}; from {planned.Start:u} to {planned.End:u} {planned.Rates}";
}
