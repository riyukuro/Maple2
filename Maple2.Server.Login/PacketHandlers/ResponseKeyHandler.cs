using System;
using Grpc.Core;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Login.Session;
using Maple2.Server.World.Service;
using static Maple2.Model.Error.MigrationError;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Login.PacketHandlers;

public class ResponseKeyHandler : PacketHandler<LoginSession> {
    public override RecvOp OpCode => RecvOp.ResponseKey;

    #region Autofac Autowired
    // ReSharper disable MemberCanBePrivate.Global
    public required WorldClient World { private get; init; }
    // ReSharper restore All
    #endregion

    private readonly RefusalLogLimiter refusals = new();

    public ResponseKeyHandler() { }

    public override void Handle(LoginSession session, IByteReader packet) {
        // CNetworkService::OnRequestKey sends ResponseKey once, on the new socket of a move.
        if (session.ReauthRefuses("ResponseKey")) {
            return;
        }
        if (session.LacksServerData) {
            session.Send(MigrationPacket.MoveResult(s_move_err_default));
            session.CutAfterSend();
            return;
        }
        long accountId = packet.ReadLong();
        ulong token = packet.Read<ulong>();
        var machineId = packet.Read<Guid>();

        try {
            var request = new MigrateInRequest {
                AccountId = accountId,
                Token = token,
                MachineId = machineId.ToString(),
            };

            // A World that hangs for less lets the player in once it goes on.
            MigrateInResponse response = World.MigrateIn(request, deadline: DateTime.UtcNow.AddSeconds(30));
            session.Init(accountId, machineId);
            session.Send(MigrationPacket.MoveResult(ok));
            // The client answers MoveResult on the login server with ServerEnter (CNetworkService::OnMoveResult),
            // and ServerEnterHandler lists the servers and characters, once, as KMS2 does.
        } catch (Exception ex) when (ex is RpcException or InvalidOperationException) {
            if (refusals.ShouldLog(DateTime.UtcNow, out int leftOut)) {
                Logger.Warning("Move of account {AccountId} to the login server refused: {Error} ({LeftOut} refusals without a line)", accountId,
                    (ex as RpcException)?.Status.Detail ?? ex.Message, leftOut);
            }
            // The World's no to the token: the client's "The entry time has passed" (code 33), the same for every case, so
            // the answer does not tell whether somebody else's token is live.
            session.Send(MigrationPacket.MoveResult(ex is RpcException {
                StatusCode: StatusCode.Unauthenticated or StatusCode.PermissionDenied or StatusCode.FailedPrecondition,
            } ? s_move_err_ExpireEnterTime : s_move_err_default));
            session.CutAfterSend();
        }
    }
}
