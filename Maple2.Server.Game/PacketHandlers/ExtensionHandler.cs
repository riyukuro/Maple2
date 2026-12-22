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

    // The early copy of a movement record goes through the field's packet queue as UserSync and RideSync do, so it
    // stays in order with them. Every other command is handled where it was, on the receive thread.
    public override bool TryHandleDeferred(GameSession session, IByteReader reader) {
        if (reader.Available < 1 || reader.Peek<ExtensionCommand>() != ExtensionCommand.RemoteMotion) {
            return false;
        }
        // Taken here, before the packet is copied into the field's queue; a copy over the limit is dropped (TakesEarlyCopy).
        return !session.Extensions.Has(ServerExtension.RemoteMotion) || !session.TakesEarlyCopy(Environment.TickCount64)
               || motion.TryHandleDeferred(session, reader);
    }

    // The ask is read on the receive thread, before the Channel request behind it is queued for the field thread.
    public override void Handle(GameSession session, IByteReader packet) {
        if (packet.Available < 1 || packet.Peek<ExtensionCommand>() != ExtensionCommand.SeamlessChannel) {
            base.Handle(session, packet);
            return;
        }
        packet.Read<ExtensionCommand>();
        if (session.Extensions.Has(ServerExtension.SeamlessChannel) && packet.Available == 6) {
            session.AskSeamless(packet.ReadShort(), packet.ReadInt());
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
}
