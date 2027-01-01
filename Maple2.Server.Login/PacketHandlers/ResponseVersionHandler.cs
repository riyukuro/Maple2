using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Login.Session;

namespace Maple2.Server.Login.PacketHandlers;

public class ResponseVersionHandler : ResponseVersionHandler<LoginSession> {
    public ResponseVersionHandler() { }

    public override void Handle(LoginSession session, IByteReader packet) {
        base.Handle(session, packet);

        if (session.Extensions.Has(ServerExtension.WebLogin) && Target.LoginTicketUrl.Length > 0) {
            session.Send(ExtensionPacket.WebLogin(Target.LoginTicketUrl));
            if (session.Extensions.Has(ServerExtension.Register)) {
                session.Send(ExtensionPacket.RegisterAddress(Target.RegisterUrl));
            }
        }
        if (session.Extensions.Has(ServerExtension.ServerData) && ServerData.Current is { } data) {
            session.Send(ExtensionPacket.ServerData(data));
        }
        session.Send(RequestPacket.Login());
    }
}
