using Maple2.PacketLib.Tools;
using Maple2.Tools;

namespace Maple2.Server.Tests;

/// <summary>Parts of a request whose form differs between the clients, written as the played client sends them.</summary>
internal static class TestRequests {
    /// <summary>The name of an interact request: the Korean client sends a list with its count, the global one a name.</summary>
    public static void WriteInteractNames(this ByteWriter writer, string entityId) {
        if (!ClientVersion.IsGms2) {
            writer.WriteInt(1);
        }
        writer.WriteString(entityId);
    }

    /// <summary>The mode of a trigger request by the Korean client's number: the global one's are one lower behind 4.</summary>
    public static void WriteTriggerMode(this ByteWriter writer, byte mode) {
        writer.WriteByte((byte) (ClientVersion.IsGms2 && mode > 4 ? mode - 1 : mode));
    }

    /// <summary>The mode of a dungeon room request by the Korean client's number: the global one's are one higher from 9 on.</summary>
    public static void WriteDungeonMode(this ByteWriter writer, byte mode) {
        writer.WriteByte((byte) (ClientVersion.IsGms2 && mode >= 9 ? mode + 1 : mode));
    }

    /// <summary>The mode byte of a sent dungeon room packet by the Korean client's number: one higher from 10 on.</summary>
    public static byte DungeonReply(byte mode) => (byte) (ClientVersion.IsGms2 && mode >= 10 ? mode + 1 : mode);

    /// <summary>The "ride alone" byte of a ride start, which the global client does not send.</summary>
    public static void WriteRideFlag(this ByteWriter writer, bool flag) {
        if (!ClientVersion.IsGms2) {
            writer.WriteBool(flag);
        }
    }

    // The flags of a movement record without any: behind the state in the global client's, before the number in the other.
    public static void WriteSyncFlagsFirst(this IByteWriter writer) {
        if (ClientVersion.IsGms2) {
            writer.WriteByte(0);
        }
    }

    public static void WriteSyncFlagsLast(this IByteWriter writer) {
        if (!ClientVersion.IsGms2) {
            writer.WriteByte(0);
        }
    }

    /// <summary>The tick behind a movement record: the global client sends its own time in front of it.</summary>
    public static void WriteSyncTick(this IByteWriter writer, int tick) {
        if (ClientVersion.IsGms2) {
            writer.WriteInt(1);
        }
        writer.WriteInt(tick);
    }
}
