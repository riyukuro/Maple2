using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class ResponseVersionHandler : ResponseVersionHandler<GameSession> {
    public override void Handle(GameSession session, IByteReader packet) {
        base.Handle(session, packet);

        // The login server refuses a client without needed data. Here the client looks itself: it may have come from a server
        // that started with an older pack.
        if (session.Extensions.Has(ServerExtension.ServerData) && ServerData.Current is { } data) {
            session.Send(ExtensionPacket.ServerData(data));
        }
        session.Send(RequestPacket.Key());
    }
}
