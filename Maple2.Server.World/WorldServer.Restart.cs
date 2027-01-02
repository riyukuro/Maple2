using Google.Protobuf;
using Maple2.Database.Storage;
using Maple2.Server.World.Restart;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.World;

// The planned restart (RestartPlans): the GM command's requests, and its time.
public partial class WorldServer {
    // RESTART_STOPS_SERVER=true: the channels and the World end their processes at a restart's time, for an owner whose
    // service manager starts them again. Without it the owner stops and starts them.
    private static readonly bool restartStops = Environment.GetEnvironmentVariable("RESTART_STOPS_SERVER")?.ToLowerInvariant() is "true" or "1";
    private static readonly TimeSpan RestartLeave = TimeSpan.FromMinutes(2);

    public Action? StopProcess { get; set; }

    public (byte[] Note, byte[] ServerKey)? ReturnNote(ReadOnlySpan<byte> planId, long accountId, ReadOnlySpan<byte> clientKey) =>
        restarts.Note(planId, accountId, clientKey, id => {
            using GameStorage.Request db = gameStorage.Context();
            return db.GetPasswordHash(id);
        });

    public AdminResponse Restart(long requester, AdminRequest.Types.Restart request) {
        switch (request.Action) {
            case 0:
                if (restarts.Cancel() is { } ended) {
                    logger.Information("Restart of {Due:u} taken back by {Requester}", ended.Due, requester);
                    Tell(new RestartState());
                }
                return new AdminResponse { Restart = State() };
            case 1:
                if (RestartPlans.Problem(request.Minutes, request.DownMinutes, request.Reason) is { } problem) {
                    return new AdminResponse { Error = 1, Message = problem, Restart = State() };
                }
                (RestartPlan plan, bool stored) = restarts.Set(TimeSpan.FromMinutes(request.Minutes), TimeSpan.FromMinutes(request.DownMinutes), request.Reason.Trim());
                logger.Information("Restart at {Due:u} for {Down}, set by {Requester}: {Reason}", plan.Due, plan.Down, requester, plan.Reason);
                string failed = Tell(State());
                return new AdminResponse {
                    Message = stored ? failed : failed + "The plan could not be stored: after the restart the players log in themselves.\n",
                    Restart = State(),
                };
            case 2:
                return new AdminResponse { Restart = State() };
            default:
                return new AdminResponse { Error = 1, Message = $"Unknown restart action {request.Action}", Restart = State() };
        }
    }

    // What a channel that comes up is told, also "none": one that was lost for a while may hold a restart that was
    // moved, came or ended since. Never with Stop: a channel that is there again after its own stop would stop again.
    public RestartState RestartReplay() => State();

    private void RestartOver() {
        logger.Information("The restart did not take place: the login is open again");
        Tell(State());
    }

    private RestartState State() {
        (RestartPlan? plan, bool closed) = restarts.Current;
        return plan == null ? new RestartState() : new RestartState {
            PlanId = ByteString.CopyFrom(plan.Id),
            Due = plan.Due.ToUnixTimeMilliseconds(),
            DownSeconds = (int) plan.Down.TotalSeconds,
            Reason = plan.Reason,
            Now = closed,
            SpreadSeconds = Spread(playerInfoLookup.GetOnlinePlayerInfos().Length),
        };
    }

    // Over how long the clients spread their return: about fifty a second, for no less than five seconds.
    internal static int Spread(int online) => Math.Clamp(online / 50, 5, 600);

    // The channels that did not take it, a line each.
    private string Tell(RestartState state) {
        string failed = string.Empty;
        foreach ((int channel, AdminResponse? _, Exception? error) in channelClients.AskAll((_, client) => client.Admin(new AdminRequest { RestartState = state }))) {
            if (error != null) {
                logger.Error(error, "Channel {Channel} not told of the restart", channel);
                failed += $"Channel {channel} was not told.\n";
            }
        }
        return failed;
    }

    private void RestartNow(RestartPlan plan) {
        logger.Information("Restart: the login is closed and the players are sent away ({Reason})", plan.Reason);
        RestartState state = State();
        if (!state.Now) {
            return; // Taken back this moment.
        }
        state.Stop = restartStops;
        Tell(state);
        if (!restartStops) {
            return;
        }
        // The World goes last: the channels' saves and logouts go through it.
        DateTime until = DateTime.UtcNow + RestartLeave;
        do {
            if (tokenSource.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5))) {
                return;
            }
        } while (playerInfoLookup.GetOnlinePlayerInfos().Any() && DateTime.UtcNow < until);
        logger.Information("Restart: the World stops");
        StopProcess?.Invoke();
    }
}
