using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.World.Service;

namespace Maple2.Server.Core.PacketHandlers;

// The extension opcode (Network/ServerExtensions.cs). A command is answered only when the connection agreed on its
// extension; any other command, or one this connection did not agree on, is dropped.
public abstract class ExtensionHandler<T> : PacketHandler<T> where T : Session {
    public override RecvOp OpCode => RecvOp.Extension;

    // How long an ask waits for the World's channel list. The ask is answered on the packet thread and the load is only a
    // word beside the channel, so a World that is slow to answer leaves the lists as they are instead of holding the session.
    public static readonly TimeSpan ChannelsDeadline = TimeSpan.FromMilliseconds(500);

    public override void Handle(T session, IByteReader packet) {
        if (packet.Available < 1) {
            return;
        }
        switch (packet.Read<ExtensionCommand>()) {
            case ExtensionCommand.ChannelLoad:
                if (session.Extensions.Has(ServerExtension.ChannelLoad) && session.TakeChannelLoadTurn(Environment.TickCount64)) {
                    SendChannelLoad(session, Channels(session));
                }
                return;
            case ExtensionCommand.SessionResume:
                if (!session.Extensions.Has(ServerExtension.SessionResume)) {
                    return;
                }
                if (packet.Available == 0) {
                    session.Leaves = true;
                } else if (packet.Available == ResumeProof.KEY_SIZE) {
                    session.OnResumeKey(packet.ReadBytes(ResumeProof.KEY_SIZE));
                }
                return;
            case ExtensionCommand.BalanceTables:
                if (session.Extensions.Has(ServerExtension.BalanceTables)) {
                    session.OnBalanceAsk();
                }
                return;
        }
    }

    // Sends the load of each channel (ExtensionPacket.ChannelLoad) when the connection agreed on it and the World
    // answered with the counts.
    public static void SendChannelLoad(T session, ChannelsResponse? channels) {
        if (channels == null || !session.Extensions.Has(ServerExtension.ChannelLoad)) {
            return;
        }
        ByteWriter? packet = ExtensionPacket.ChannelLoad(channels, Target.ChannelCapacity);
        if (packet != null) {
            session.Send(packet);
        }
    }

    // The World's channel list, or null when the World does not answer.
    protected abstract ChannelsResponse? Channels(T session);
}
