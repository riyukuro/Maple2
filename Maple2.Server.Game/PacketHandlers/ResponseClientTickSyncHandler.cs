using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

// The client's answer to RequestClientTickSync (CNetworkService::OnRequestClientTickSync, written by FUN_1401fa580):
// the server's int back, then the client's elapsed time. The server asks when a stun starts (StunWatch); it keeps the
// client's tick from the heartbeat (ResponseHeartbeat, the same pair), so that of this one is read and dropped.
public class ResponseClientTickSyncHandler : PacketHandler<GameSession> {
    public override RecvOp OpCode => RecvOp.ResponseClientTickSync;

    public override void Handle(GameSession session, IByteReader packet) {
        int number = packet.ReadInt(); // The server's number, echoed.
        packet.ReadInt(); // The client's elapsed time.
        // The op is taken before the login too, when there is no player yet.
        if (session.Player?.Field is { } field) {
            session.Config.StunWatch.Answered(number, field.FieldTick);
        }
    }
}
