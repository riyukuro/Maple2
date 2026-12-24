using Grpc.Core;
using Maple2.Server.World.Service;
using Serilog;
using Serilog.Events;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.Util.Sync;

// World calls whose answer nobody reads. NotifyMail and Tell send theirs without waiting. Asked on a field's thread, a
// waited one held every player of the field until the World answered, once per recipient (a wedding's guests, the OX
// quiz payments). A mail notice that fails only costs the badge, the mail is there at the next mailbox load.
// Two calls sent like this may reach the World in either order, so what has to arrive in order is still waited for
// (a plot's changes, chat lines, the black market's search list).
public static class WorldNotices {
    internal static TimeSpan NoticeWait = TimeSpan.FromSeconds(10);

    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(WorldNotices));

    // Tells the other channels about a plot change that is stored and shown here already. Waited for, so that the
    // changes of a plot arrive in their order. A World that does not answer in time costs the other channels this
    // change (their copy of the plot is behind until the map is loaded again), not the rest of the caller's request.
    public static void TellPlotChange(this WorldClient world, FieldPlotRequest request) {
        try {
            world.UpdateFieldPlot(request);
        } catch (Exception ex) {
            Logger.Warning(ex, "Change of plot {PlotNumber} in map {MapId} not sent to the other channels", request.PlotNumber, request.MapId);
        }
    }

    // Tells the recipient's game server about a new mail (the mailbox badge), if they are online.
    public static void NotifyMail(this WorldClient world, long characterId, long mailId) {
        world.NotifyMail(new MailNotificationRequest {
            CharacterId = characterId,
            MailId = mailId,
        });
    }

    // As above for a notice that says more: a recipient known by account, or the gift the mail brings.
    public static void NotifyMail(this WorldClient world, MailNotificationRequest notice) =>
        Send(notice, deadline => world.MailNotificationAsync(notice, deadline: deadline), LogEventLevel.Debug);

    // The World is told and nobody waits for it: the request is complete when it is handed over.
    public static void Tell(this WorldClient world, GuildRequest request) =>
        Send(request, deadline => world.GuildAsync(request, deadline: deadline), LogEventLevel.Warning);

    public static void Tell(this WorldClient world, ChatRequest request) =>
        Send(request, deadline => world.ChatAsync(request, deadline: deadline), LogEventLevel.Warning);

    public static void Tell(this WorldClient world, MarriageRequest request) =>
        Send(request, deadline => world.MarriageAsync(request, deadline: deadline), LogEventLevel.Warning);

    public static void Tell(this WorldClient world, MentoringRequest request) =>
        Send(request, deadline => world.MentoringAsync(request, deadline: deadline), LogEventLevel.Warning);

    public static void Tell(this WorldClient world, PlayerWarpRequest request) =>
        Send(request, deadline => world.PlayerWarpAsync(request, deadline: deadline), LogEventLevel.Warning);

    public static void Tell(this WorldClient world, TimeEventRequest request) =>
        Send(request, deadline => world.TimeEventAsync(request, deadline: deadline), LogEventLevel.Warning);

    // NotFound is a receiver who is not online: nobody to tell, and nothing is logged.
    private static void Send<T>(object request, Func<DateTime, AsyncUnaryCall<T>> ask, LogEventLevel level) {
        try {
            AsyncUnaryCall<T> call = ask(DateTime.UtcNow + NoticeWait);
            call.ResponseAsync.ContinueWith(task => {
                if (task.Exception?.InnerException is { } ex and not RpcException { StatusCode: StatusCode.NotFound }) {
                    Logger.Write(level, ex, "World not told: {Kind} {Request}", request.GetType().Name, request);
                }
                call.Dispose();
            }, TaskScheduler.Default);
        } catch (Exception ex) {
            Logger.Write(level, ex, "World not told: {Kind} {Request}", request.GetType().Name, request);
        }
    }
}
