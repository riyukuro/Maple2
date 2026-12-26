using Maple2.Tools;

namespace Maple2.Server.Tests.Core;

// The mode byte the client reads for a mode of the Korean client, where the global client's numbers differ.
public static class WireModes {
    // The global client has one more mode before the closing photo (10).
    public static byte RoomDungeon(int mode) => (byte) (ClientVersion.IsGms2 && mode >= 10 ? mode + 1 : mode);
}
