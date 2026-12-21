using Grpc.Core;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Game.PacketHandlers;

public class ExtensionHandler : ExtensionHandler<GameSession> {
    // The channel list of a game connection (the minimap's and system menu's): a World that does not answer in this
    // time leaves the lists as they are.
    private static readonly TimeSpan ChannelsDeadline = TimeSpan.FromSeconds(2);

    protected override ChannelsResponse? Channels(GameSession session) {
        try {
            return session.World.Channels(new ChannelsRequest(), deadline: DateTime.UtcNow.Add(ChannelsDeadline));
        } catch (RpcException ex) {
            Logger.Warning("Channel load not sent: {Status}", ex.StatusCode);
            return null;
        }
    }
}
