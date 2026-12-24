using Grpc.Core;
using Maple2.Server.World.Service;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.Util.Sync;

// World calls whose answer nobody reads. The mail notice is sent without waiting for it. Asked on a field's thread, a waited
// notice held every player of the field until the World answered, once per recipient (a wedding's guests, the
// OX quiz payments); a notice that fails only costs the badge, the mail is there at the next mailbox load.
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
    public static void NotifyMail(this WorldClient world, MailNotificationRequest notice) {
        try {
            AsyncUnaryCall<MailNotificationResponse> call = world.MailNotificationAsync(notice, deadline: DateTime.UtcNow + NoticeWait);
            call.ResponseAsync.ContinueWith(task => {
                if (task.Exception?.InnerException is { } ex and not RpcException { StatusCode: StatusCode.NotFound }) {
                    Logger.Debug(ex, "Mail notice not delivered CharacterId={CharacterId} AccountId={AccountId} MailId={MailId}", notice.CharacterId, notice.AccountId, notice.MailId);
                }
                call.Dispose();
            }, TaskScheduler.Default);
        } catch (Exception ex) {
            Logger.Debug(ex, "Mail notice not sent CharacterId={CharacterId} AccountId={AccountId} MailId={MailId}", notice.CharacterId, notice.AccountId, notice.MailId);
        }
    }
}
