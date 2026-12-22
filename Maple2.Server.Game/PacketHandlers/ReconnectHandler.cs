using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

// Reconnect 0x05: after a lost link the client connects to the game server again and, in place of ResponseKey,
// sends the account id, the character id, the attempt, the packet sequence, the machine id and the context the
// server gave it (CNetworkService::OnRequestKey, CReconnectionManagerCli::SendReconnectRequest). It does so only
// when the server turned reconnection on (Gvg group 43, option 0 = 1) and sent a context of mode 1, which this server
// does for a client with the extension SessionResume alone. Nothing in the retail request proves the account, so such
// a client writes a code after it that only it can make for this connection (ResumeProof); without the extension every
// request is refused. Every refusal is the same: the client quits to the login scene, and only the log here says that
// nothing was resumed. Refusals are not counted per address: a code cannot be guessed, and a count would only shut out
// the player who shares an address with somebody who tries.
public class ReconnectHandler : PacketHandler<GameSession> {
    public override RecvOp OpCode => RecvOp.Reconnect;

    public override void Handle(GameSession session, IByteReader packet) {
        ReconnectRequest request = ReconnectRequest.Read(packet);
        if (!session.Extensions.Has(ServerExtension.SessionResume)) {
            Logger.Information("Refused reconnect for account {AccountId}, character {CharacterId}", request.AccountId, request.CharacterId);
            session.Send(ReconnectPacket.Refuse());
            return;
        }

        byte[] code = packet.Available == ResumeProof.SIZE ? packet.ReadBytes(ResumeProof.SIZE) : [];
        if (session.ResumeFor(request, code)) {
            return;
        }

        Logger.Information("Refused resume for account {AccountId}, character {CharacterId} from {Address}", request.AccountId, request.CharacterId,
            AddressKey.Of(session.RemoteAddress));
        session.Send(ReconnectPacket.Refuse());
        session.Disconnect();
    }
}
