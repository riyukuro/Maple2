using System.Numerics;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.PacketHandlers;

public class StateHandler : FieldPacketHandler {
    public override RecvOp OpCode => RecvOp.State;

    private enum Command : byte {
        Jump = 0,
        Land = 1,
    }
    public override void Handle(GameSession session, IByteReader packet) {
        var command = packet.Read<Command>();
        packet.ReadByte(); // argument
        packet.ReadInt(); // client tick
        if (command == Command.Jump) {
            packet.Read<Vector3>(); // position
        }

        switch (command) {
            case Command.Jump:
                HandleJump(session);
                break;
        }
    }

    private static void HandleJump(GameSession session) {
        // Only the count is held back: the client expects no answer and the jump itself is in its position syncs.
        if (!session.Progress.TakeJump(session, Environment.TickCount64)) {
            return;
        }
        session.ConditionUpdate(ConditionType.jump, codeLong: session.Field?.MapId ?? 0);
    }
}
