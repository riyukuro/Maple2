using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;

namespace Maple2.Server.Game.Util;

// Visitors of a home who have to leave: the owner set the home to private or blocked one of them. The owner can do
// both from any map, and homes run on a server of their own, so the servers are told through the World.
public static class HomeVisitors {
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

    // The visitors of owner's home, on every server: without a server for instances each channel has its own copy of a
    // home, so the others are told also when this server has one. The change is stored before; no database context is
    // open here, as the World may take its time.
    public static void MoveOutEverywhere(GameSession owner, long visitorId) {
        if (owner.Field is HomeFieldManager here && here.OwnerId == owner.AccountId) {
            MoveOut(here, visitorId);
        } else if (owner.FieldFactory.FindHome(owner.AccountId) is { } home) {
            // On the home's thread, as from another server: the owner is on another field.
            home.RunOnField(() => MoveOut(home, visitorId));
        }
        if (!owner.Player.Value.Home.IsHomeSetup) {
            return;
        }
        owner.World.TellPlotChange(new FieldPlotRequest {
            IgnoreChannel = GameServer.GetChannel(),
            MapId = Constant.DefaultHomeMapId,
            HomeVisitorsOut = new FieldPlotRequest.Types.HomeVisitorsOut {
                OwnerId = owner.AccountId,
                VisitorId = visitorId,
            },
        });
    }
}
