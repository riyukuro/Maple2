using System.Net;
using Maple2.Server.Game.Util;
using Grpc.Core;
using Maple2.Model.Error;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using static Maple2.Model.Error.MigrationError;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Game.PacketHandlers;

// On the field thread, as the channel change (ChannelHandler): the save holds what the packets before it gave.
public class QuitHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.RequestQuit;

    // Queued on the field thread, and the receive thread waits for it (FieldPacketHandler.QueueAndWait).
    public override bool TryHandleDeferred(GameSession session, IByteReader reader) => QueueAndWait(session, reader);

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        bool quitGame = packet.ReadBool();

        // Reset map to return map
        int mapBefore = session.Player.Value.Character.MapId;
        if (session.Player.Value.Character.ReturnMaps.Peek() is not 0) {
            session.Player.Value.Character.MapId = session.Player.Value.Character.ReturnMaps.Peek();
        }

        // Fully close client
        if (quitGame) {
            session.LeaveServer();
            return;
        }

        // A save that did not store sends no client to the character list, which would load the state from before it
        // (GameSession.MigrationSave, which ends the session of a save that failed). A refused quit, and one the World
        // refuses or does not answer after the save stored, puts the return map set above back, and the player plays on:
        // the client shows the move error box (CNetworkService::OnGameToLogin) and stays in the game.
        void Undo() => session.Player.Value.Character.MapId = mapBefore;
        session.SaveForMove(Undo, stored: () => Quit(session, Undo), refused: () => {
            session.Send(MigrationPacket.GameToLoginError(session.MoveSaveError));
        });
    }

    private void Quit(GameSession session, Action undo) {
        try {
            var request = new MigrateOutRequest {
                AccountId = session.AccountId,
                CharacterId = session.CharacterId,
                MachineId = session.MachineId.ToString(),
                Server = Server.World.Service.Server.Login,
            };

            MigrateOutResponse response = World.MigrateOut(request, deadline: DateTime.UtcNow.Add(ChannelHandler.MoveCallDeadline));
            if (!PlayerWarpUtil.TryEndpoint(response.IpAddress, response.Port, out IPEndPoint? endpoint)) {
                Logger.Error("{Where}: the World server answered with the address '{Address}' port {Port} for character {CharacterId}", "Quit to login", response.IpAddress, response.Port, session.CharacterId);
                Refuse(session, undo, s_move_err_default);
                return;
            }
            session.Send(MigrationPacket.GameToLogin(endpoint, response.Token));
            session.LeaveServer();
        } catch (RpcException ex) {
            Logger.Warning("Quit of character {CharacterId} to the character list refused by the World server: {Status}", session.CharacterId, ex.StatusCode);
            Refuse(session, undo, GameSession.MoveRefusedError(ex.StatusCode));
        } catch {
            session.Disconnect();
            throw;
        }
    }

    private static void Refuse(GameSession session, Action undo, MigrationError error) {
        undo();
        session.MigrationRefused();
        session.Send(MigrationPacket.GameToLoginError(error));
    }
}
