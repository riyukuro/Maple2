using Maple2.Server.Core.Constants;

namespace Maple2.Server.Game.Util;

// The sync number (SyncNumber): the client keeps the last one the server sent (CNetworkService::OnSyncNumber) and writes
// it as the first byte of each UserSync and RideSync (state.cpp:491, 547). The original server sends a new one after a move the server
// makes (the player's own UserMoveByPortal), after the player's own mount and dismount (ResponseRide 0 and 1), right
// before a cut scene shows the interface again (Cinematic 1 with 0) and in a revive the player asked for, after
// RevivalConfirm. A sync with an older number was written before the client knew of the move and is dropped.
public static class SyncNumberRules {
    // How long after a new number a sync with another number is dropped. The client echoes a new number with its next
    // sync (the original server: an old number only within a second of the new one); a client that never echoes it keeps moving
    // after this, so a missed number cannot freeze the player (chosen here).
    public const long StaleWindowMs = 2000;

    private static SendOp Op(byte[] packet, int length) => length >= 2 ? (SendOp) (packet[1] << 8 | packet[0]) : 0;

    private static int IntAt(byte[] packet, int offset) => BitConverter.ToInt32(packet, offset);

    // The packets after which the server sends a new number: the player's own portal move and own mount or dismount.
    public static bool NewAfter(byte[] packet, int length, int ownObjectId) {
        switch (Op(packet, length)) {
            case SendOp.UserMoveByPortal:
                return length >= 6 && IntAt(packet, 2) == ownObjectId;
            case SendOp.ResponseRide:
                return length >= 7 && packet[2] is 0 or 1 && IntAt(packet, 3) == ownObjectId;
            default:
                return false;
        }
    }

    // The packets before which the server sends a new number: the cut scene's interface shown again (Cinematic 1, 0).
    public static bool NewBefore(byte[] packet, int length) =>
        length == 4 && Op(packet, length) == SendOp.Cinematic && packet[2] == 1 && packet[3] == 0;

    // A sync is used when it carries the current number, or once the window after the last new number is over.
    public static bool Accepts(byte received, byte current, long now, long lastNewTick) =>
        received == current || now - lastNewTick >= StaleWindowMs;
}
