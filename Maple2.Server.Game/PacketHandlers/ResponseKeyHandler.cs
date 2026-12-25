using Grpc.Core;
using Maple2.Model.Error;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Core.Packets;
using Maple2.Database.Storage;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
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

    private readonly RefusedEntries refused = new(MigrationTracker.TokenLifetime);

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

        // The client's own next try after an entry this server refused: the same answer, not "used token".
        if (refused.TryGet(token, accountId, machineId, DateTime.UtcNow, out ByteWriter answer, out string reason)) {
            Logger.Information("Entry of account {AccountId} refused as before: {Reason}", accountId, reason);
            session.Send(answer);
            session.Disconnect();
            return;
        }

        // Set once the World let the entry in: its token is used then, and a refusal below is remembered.
        MigrateInResponse? response = null;
        try {
            Logger.Information("LOGIN USER TO GAME: {AccountId}", accountId);

            var request = new MigrateInRequest {
                AccountId = accountId,
                Token = token,
                MachineId = machineId.ToString(),
                Channel = GameServer.GetChannel(),
            };

            // A World that hangs for less lets the player in once it goes on.
            response = World.MigrateIn(request, deadline: DateTime.UtcNow.AddSeconds(30));
            if (!session.EnterServer(accountId, machineId, response)) {
                // EnterServer sent its answer already: a second one showed the client's error box twice. No answer
                // for a session whose close began: there is nothing to repeat.
                Logger.Error("Failed to login to game for accountId:{AccountId}: character {CharacterId} was refused", accountId, response.CharacterId);
                if (session.EntryRefusal is { } refusal) {
                    refused.Add(token, accountId, machineId, refusal.Answer, refusal.Reason, DateTime.UtcNow);
                }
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
            Refuse(s_move_err_default, "a reset is being stored");
        } catch (RpcException ex) when (response == null
                && ex.StatusCode is (StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.FailedPrecondition)) {
            // The World's no to the token, and which of the cases it is (WorldService.MigrateIn): one line, no fault.
            Logger.Warning("Entry of account {AccountId} refused: {Reason}", accountId, ex.Status.Detail);
            // A token that is used, expired or unknown: the client's "The entry time has passed" (code 33).
            Refuse(ex.StatusCode == StatusCode.Unauthenticated ? s_move_err_ExpireEnterTime : s_move_err_default, ex.Status.Detail);
        } catch (Exception ex) when (ex is RpcException or InvalidOperationException) {
            Logger.Error(ex, "Failed to login to game for accountId:{AccountId}", accountId);
            // The World hangs or is down (the token, the guild or the clubs could not be asked): the client's own text for
            // it. The entry is refused then, not made without them: every later step of it asks the World as well.
            Refuse(ex is RpcException { StatusCode: StatusCode.Unavailable or StatusCode.DeadlineExceeded } ? s_move_err_no_server : s_move_err_default,
                "the entry failed");
        }

        void Refuse(MigrationError error, string why) {
            ByteWriter result = MigrationPacket.MoveResult(error);
            if (response != null) {
                refused.Add(token, accountId, machineId, result, why, DateTime.UtcNow);
            }
            session.Send(result);
            session.Disconnect();
        }
    }
}
