using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Game.PacketHandlers;

public class AttributePointHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.AttributePoint;

    private enum Command : byte {
        Increment = 2,
        Reset = 3,
    }

    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        switch (command) {
            case Command.Increment:
                HandleIncrement(session, packet);
                return;
            case Command.Reset:
                HandleReset(session);
                return;
        }
    }

    private void HandleIncrement(GameSession session, IByteReader packet) {
        byte stat = packet.ReadByte();
        // The client sends the amount: 1 from the plus button, or the number typed into the stat dialog.
        // The global client sends no amount: a packet is one point (its CStatPointManager::RequestAdd).
        int amount = ClientVersion.IsGms2 ? 1 : packet.ReadInt();
        if (!BasicAttributeIds.TryServerStat(stat, out BasicAttribute type)) {
            return; // no stat of the client's table
        }
        session.Config.AllocateStatPoint(type, amount);
    }

    private void HandleReset(GameSession session) {
        session.Config.ResetStatPoints();
    }
}
