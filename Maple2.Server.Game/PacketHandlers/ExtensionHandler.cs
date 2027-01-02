using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.World.Service;

namespace Maple2.Server.Game.PacketHandlers;

public class ExtensionHandler : ExtensionHandler<GameSession> {
    private readonly RemoteMotionHandler motion = new();
    private readonly ServerWindowHandler windows = new();
    private readonly ServerBlockHandler blocks = new();

    // The early copy of a movement record goes through the field's packet queue as UserSync and RideSync do, so it
    // stays in order with them. Every other command is handled where it was, on the receive thread.
    public override bool TryHandleDeferred(GameSession session, IByteReader reader) {
        if (reader.Available < 1) {
            return false;
        }
        ExtensionCommand command = reader.Peek<ExtensionCommand>();
        if (command == ExtensionCommand.ServerWindows) {
            // On the field thread as well: a press may give items. Dropped here when it is too long or one too many.
            if (!session.Extensions.Has(ServerExtension.ServerWindows) || reader.Available > ServerWindowRequest.MaxSize + 1
                || !session.TakesWindowRequest(Environment.TickCount64)) {
                return true;
            }
            // The hello answers the offer, which goes out at the entry: it comes while the client still loads the field,
            // when the field takes nothing yet. It gives nothing and moves nothing, so it is taken here.
            if (reader.Available > 1 && reader.Peek<ushort>() >> 8 == ServerWindowRequest.HelloKind) {
                Take(session, reader);
                return true;
            }
            if (reader.Available > 1 && reader.Peek<ushort>() >> 8 == ServerWindowRequest.PressKind && !session.TakesPress(Environment.TickCount64)) {
                return true;
            }
            return windows.TryHandleDeferred(session, reader);
        }
        if (command == ExtensionCommand.ServerBlocks) {
            // As the windows: on the field thread, and what is too long or too much is dropped before it is copied. The
            // hello was taken before the key (GameSession.TakesEarly); a second one is nothing.
            return session.Blocks == null || reader.Available < 2 || !session.TakesBlockRequest((byte) (reader.Peek<ushort>() >> 8), reader.Available - 1)
                   || blocks.TryHandleDeferred(session, reader);
        }
        if (command != ExtensionCommand.RemoteMotion) {
            return false;
        }
        // Taken here, before the packet is copied into the field's queue; a copy over the limit is dropped (TakesEarlyCopy).
        return !session.Extensions.Has(ServerExtension.RemoteMotion) || !session.TakesEarlyCopy(Environment.TickCount64)
               || motion.TryHandleDeferred(session, reader);
    }

    // The ask is read on the receive thread, before the Channel request behind it is queued for the field thread.
    public override void Handle(GameSession session, IByteReader packet) {
        if (packet.Available == 2 + ReturnProof.PLAN_SIZE + ReturnProof.KEY_SIZE && packet.Peek<ExtensionCommand>() == ExtensionCommand.ServerRestart) {
            packet.Read<ExtensionCommand>();
            if (session.Extensions.Has(ServerExtension.ServerRestart) && packet.ReadByte() == 0) {
                session.AskReturnNote(packet.ReadBytes(ReturnProof.PLAN_SIZE), packet.ReadBytes(ReturnProof.KEY_SIZE));
            }
            return;
        }
        if (packet.Available < 1 || packet.Peek<ExtensionCommand>() != ExtensionCommand.SeamlessChannel) {
            if (packet.Available >= 1 && packet.Peek<ExtensionCommand>() == ExtensionCommand.ServerRates) {
                ServerRatesRequest.Take(session, packet);
                return;
            }
            base.Handle(session, packet);
            return;
        }
        packet.Read<ExtensionCommand>();
        if (session.Extensions.Has(ServerExtension.SeamlessChannel) && packet.Available == 6) {
            session.AskSeamless(packet.ReadShort(), packet.ReadInt());
        }
    }

    // Bytes that are no request are dropped.
    private static void Take(GameSession session, IByteReader packet) {
        packet.Read<ExtensionCommand>();
        if (ServerWindowRequest.Read(packet.ReadBytes(packet.Remaining())) is { } request) {
            session.Windows?.Handle(request);
        }
    }

    // The channel list of a game connection (the minimap's and system menu's): a World that does not answer within
    // ChannelsDeadline leaves the lists as they are.
    protected override ChannelsResponse? Channels(GameSession session) {
        try {
            return session.World.Channels(new ChannelsRequest(), deadline: DateTime.UtcNow.Add(ChannelsDeadline));
        } catch (RpcException ex) {
            Logger.Warning("Channel load not sent: {Status}", ex.StatusCode);
            return null;
        }
    }

    // ExtensionCommand.RemoteMotion: passes the copy of a record that just started on to the other players that agreed
    // on the extension. Only that: the player's own position, fall, distance and move checks are of the record itself,
    // which still comes in its UserSync or RideSync. Not public, so the handler scan leaves it out (PacketHandlerScan).
    internal sealed class RemoteMotionHandler : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.Extension;

        public override void Handle(GameSession session, IByteReader packet) {
            if (session.State != SessionState.Connected || session.Field == null || !session.Extensions.Has(ServerExtension.RemoteMotion)) {
                return;
            }
            packet.Read<ExtensionCommand>();
            bool ride = packet.ReadBool();
            // As RideSync: without a ride the record would still move the player.
            if (ride && session.Ride?.Ride == null) {
                return;
            }
            // As UserSync: a copy written before the client had the last new number is dropped.
            if (!session.AcceptsSync(packet.ReadByte())) {
                return;
            }
            StateSync? record = GuideObjectSyncHandler.ReadRecord(packet);
            if (record == null) {
                return;
            }
            if (MoveCheck.Refuses(session)
                && !session.Player.Moves.Near(record.Position, Environment.TickCount64, session.Player.MoveBound())) {
                // The record itself is refused when it comes (UserSyncHandler), and the player is put back then.
                return;
            }

            using var buffer = new PoolByteWriter();
            buffer.Early(session.Player.ObjectId, record, ride);
            session.Field.Broadcast(buffer, ServerExtension.RemoteMotion, sender: session);
        }
    }

    // ExtensionCommand.ServerWindows: what the player did in a window the server described.
    internal sealed class ServerWindowHandler : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.Extension;

        public override void Handle(GameSession session, IByteReader packet) {
            if (session.State == SessionState.Connected && session.Field != null) {
                Take(session, packet);
            }
        }
    }

    // ExtensionCommand.ServerBlocks: a press on a panel or place of this server, or what the player sees of it.
    internal sealed class ServerBlockHandler : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.Extension;

        public override void Handle(GameSession session, IByteReader packet) {
            if (session.State != SessionState.Connected || session.Field == null) {
                return;
            }
            packet.Read<ExtensionCommand>();
            if (ServerBlockRequest.Read(packet.ReadBytes(packet.Remaining())) is { } request) {
                session.Blocks?.Handle(request);
            }
        }
    }
}
