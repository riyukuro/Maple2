using System.Numerics;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.PacketHandlers;

public class LoadUgcMapHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestLoadUgcMap;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required GameStorage GameStorage { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        // Sent with the field key of the loaded map, as ResponseFieldEnter (CSceneStateGame::vfunc_1).
        if (!GameSession.FieldKeyMatches(packet.ReadInt())) {
            Logger.Debug("Dropped a ugc map load with another field key");
            return;
        }
        if (session.Field == null) {
            return;
        }

        List<PlotCube> plotCubes = session.Field.CubesToLoad(session.Player, out List<FieldLiftable> lifts);

        if (session.Field is not HomeFieldManager homeFieldManager) {
            // A design lab room's cubes count too; LoadPlots sends them after the plots' cubes.
            session.Send(LoadUgcMapPacket.Load(plotCubes.Count + (session.Field.DesignLabCubes?.Count ?? 0)));
            if (session.Field.DesignLabCubes != null && session.Field.DesignLabOwner == session.CharacterId) {
                // The owner's build tool: the lab map as a massive construction field for this channel and account.
                // An update (not an add, which skips an id the client holds) so an entry on another channel replaces it.
                session.Send(GameEventPacket.Reload(DesignLabRules.ConstructionEvent(GameServer.GetChannel(), session.AccountId)));
            }

            LoadPlots(session, plotCubes, lifts);
            return;
        }

        if (CharacterLimits.RefuseHomeLoad(session, Environment.TickCount64)) {
            return;
        }

        using GameStorage.Request db = GameStorage.Context();
        // get home from db because session.Player.Value will not always be the owner of the home
        Home? home = db.GetHome(homeFieldManager.OwnerId);
        if (home == null) {
            return;
        }

        // Check if current plot is planner
        Plot? indoor = session.Housing.GetFieldPlot();
        if (indoor is null) {
            return;
        }
        if (indoor.IsPlanner) {
            home.EnterPlanner(indoor.PlotMode);
        }

        List<PlotCube> entryPortals = plotCubes.Where(x => x.ItemId is Constant.PortalEntryId).ToList();
        if (entryPortals.Count > 0) {
            PlotCube entryPortal = entryPortals.OrderBy(_ => Random.Shared.Next()).First();
            session.Player.Position = entryPortal.Position;
            session.Player.Rotation = new Vector3(0, 0, entryPortal.Rotation);
            session.Player.Rotation -= new Vector3(0, 0, 180);
        } else {
            session.Player.Position = home.CalculateSafePosition(plotCubes);
        }

        // Technically this sends home details to all players who enter map (including passcode)
        // but you would already know passcode if you entered the map.
        session.Send(LoadUgcMapPacket.LoadHome(plotCubes.Count, home, session.AccountId));

        LoadPlots(session, plotCubes, lifts);
    }

    private static void LoadPlots(GameSession session, List<PlotCube> plotCubes, List<FieldLiftable> lifts) {
        if (session.Field is null) return;
        lock (session.Field.Plots) {
            List<Plot> allPlots = session.Field.Plots.Values.ToList();
            session.Send(LoadCubesPacket.PlotOwners(allPlots.Where(x => x.State is PlotState.Taken).ToList()));
            // Before the cubes: the client looks a cube's liftable up once, when it makes the cube
            // (CubeMapInformationService::FUN_1410cf5c0, cubemapinformationservice_3.cpp:5689), and it asks for the field
            // only when all of them are made.
            foreach (FieldLiftable lift in lifts) {
                session.Send(LiftablePacket.Add(lift));
            }
            session.Send(LoadCubesPacket.Load(plotCubes));
            // A design lab room's cubes (plot 0): a player who enters sees what the script and the owner built. Their own
            // LoadCubes (a load adds) under the layer's lock, so a cube removed while this player loads is not sent.
            session.Field.DesignLabCubes?.SendTo(session.Send);
            session.Send(LoadCubesPacket.PlotState(allPlots));
            session.Send(LoadCubesPacket.PlotExpiry(allPlots.Where(x => x.State is not PlotState.Open).ToList()));
        }
    }
}
