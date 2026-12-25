using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Database.Storage;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;
// ReSharper disable once RedundantUsingDirective
using static Maple2.Model.Error.MigrationError;

namespace Maple2.Server.Game.PacketHandlers;

public class ResponseKeyHandler : PacketHandler<GameSession> {
    public override RecvOp OpCode => RecvOp.ResponseKey;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    public override void Handle(GameSession session, IByteReader packet) {
        // The client sends the key once per game server socket (CNetworkService::OnRequestKey, networkservice.cpp:865,
        // on the server's one RequestKey): a second one on a socket that is in game is cut.
        if (session.AccountId != 0) {
            Logger.Warning("ResponseKey on a socket that holds account {AccountId}: cut", session.AccountId);
            session.Cut();
            return;
        }
        long accountId = packet.ReadLong();
        ulong token = packet.Read<ulong>();
        var machineId = packet.Read<Guid>();

        try {
            Logger.Information("LOGIN USER TO GAME: {AccountId}", accountId);

            var request = new MigrateInRequest {
                AccountId = accountId,
                Token = token,
                MachineId = machineId.ToString(),
                Channel = GameServer.GetChannel(),
            };

            // A World that hangs for less lets the player in once it goes on.
            MigrateInResponse response = World.MigrateIn(request, deadline: DateTime.UtcNow.AddSeconds(30));
            if (!session.EnterServer(accountId, machineId, response)) {
                // Each refusal of EnterServer sent its move error (MoveResult) already: a second one showed the
                // client's error box twice. Only the close is left.
                Logger.Error("Failed to login to game for accountId:{AccountId}: character {CharacterId} was refused", accountId, response.CharacterId);
                session.Disconnect();
                return;
            }

            // Finalize
            session.Send(Packet.Of(SendOp.World));
        } catch (ResetRunningException ex) {
            // The load waited its time for a reset being stored (GameSession.ResetWait): a failed load as the others,
            // the client told and the session closed, so the player can log in again once the reset is done. It
            // used to escape the handler: no answer and the session left open, half entered.
            Logger.Warning(ex, "Failed to login to game for accountId:{AccountId}: a reset is being stored", accountId);
            session.Send(MigrationPacket.MoveResult(s_move_err_default));
            session.Disconnect();
        } catch (RpcException ex) when (ex.StatusCode is
                (StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.FailedPrecondition) {
            // The World's no to the token, and which of the cases it is (WorldService.MigrateIn): one line, no fault.
            Logger.Warning("Entry of account {AccountId} refused: {Reason}", accountId, ex.Status.Detail);
            // A token that is used, expired or unknown: the client's "The entry time has passed" (code 33).
            session.Send(MigrationPacket.MoveResult(ex.StatusCode == StatusCode.Unauthenticated ? s_move_err_ExpireEnterTime : s_move_err_default));
            session.Disconnect();
        } catch (Exception ex) when (ex is RpcException or InvalidOperationException) {
            Logger.Error(ex, "Failed to login to game for accountId:{AccountId}", accountId);
            // The World hangs or is down (the token, the guild or the clubs could not be asked): the client's own text for
            // it. The entry is refused then, not made without them: every later step of it asks the World as well.
            if (ex is RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded }) {
                session.Send(MigrationPacket.MoveResult(s_move_err_no_server));
                session.Disconnect();
                return;
            }
            session.Send(MigrationPacket.MoveResult(s_move_err_default));
            session.Disconnect();
        }
    }
}
