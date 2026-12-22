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
// a client writes its resume token after it (ResumeToken); without the extension every request is refused.
// Every refusal is the same: the client quits to the login scene, and only the log here says nothing was resumed.
public class ReconnectHandler : PacketHandler<GameSession> {
    public override RecvOp OpCode => RecvOp.Reconnect;

    private readonly ResumeTryLimiter tries = new();

    public override void Handle(GameSession session, IByteReader packet) {
        ReconnectRequest request = ReconnectRequest.Read(packet);
        if (!session.Extensions.Has(ServerExtension.SessionResume)) {
            Logger.Information("Refused reconnect for account {AccountId}, character {CharacterId}", request.AccountId, request.CharacterId);
            session.Send(ReconnectPacket.Refuse());
            return;
        }

        string address = AddressKey.Of(session.RemoteAddress);
        byte[] token = packet.Available == ResumeToken.SIZE ? packet.ReadBytes(ResumeToken.SIZE) : [];
        if (tries.Allows(address) && session.ResumeFor(request, token)) {
            return;
        }

        tries.Refused(address);
        Logger.Information("Refused resume for account {AccountId}, character {CharacterId} from {Address}", request.AccountId, request.CharacterId, address);
        session.Send(ReconnectPacket.Refuse());
        session.Disconnect();
    }
}
