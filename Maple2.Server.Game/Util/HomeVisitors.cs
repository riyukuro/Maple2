using Grpc.Core;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// Visitors of a home who have to leave: the owner set the home to private or blocked one of them. The owner can do
// both from any map, and homes run on a server of their own, so the servers are told through the World.
public static class HomeVisitors {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(HomeVisitors));

    // The visitors leave the way a kicked one does. visitorId is the account that has to leave, 0 for everyone; the
    // owner always stays.
    public static void MoveOut(HomeFieldManager home, long visitorId) {
        foreach (FieldPlayer player in home.Players.Values) {
            GameSession visitor = player.Session;
            if (visitor.AccountId == home.OwnerId || visitorId != 0 && visitor.AccountId != visitorId) {
                continue;
            }
            visitor.Send(HomeBlockPacket.Result(HomeBlockPacket.Error.Kicked));
            visitor.ReturnField();
        }
    }

    // The same for a home this server does not have.
    public static void MoveOutElsewhere(GameSession owner, long visitorId) {
        if (!owner.Player.Value.Home.IsHomeSetup) {
            return;
        }
        try {
            owner.World.UpdateFieldPlot(new FieldPlotRequest {
                IgnoreChannel = GameServer.GetChannel(),
                MapId = Constant.DefaultHomeMapId,
                HomeVisitorsOut = new FieldPlotRequest.Types.HomeVisitorsOut {
                    OwnerId = owner.AccountId,
                    VisitorId = visitorId,
                },
            });
        } catch (RpcException ex) {
            Logger.Warning(ex, "Visitors of home {OwnerId} not moved out on the other servers", owner.AccountId);
        }
    }
}
