using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Login.PacketHandlers;

public class ExtensionHandler : ExtensionHandler<LoginSession> {
    protected override ChannelsResponse? Channels(LoginSession session) => session.ChannelsForLoad();
}
