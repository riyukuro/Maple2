using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Game.Packets;

// Gvg 0x006D: the server's option groups, read by CNetworkService::OnGvg (networkservice.cpp:811, @0x14153a8f0): a
// count, then per group its kind (int) and the kind's body. Kinds 1, 7, 25, 34, 42 and 43; any other is an assert.
public static class GvgPacket {
    private const int ContentShutdownKind = 7;
    private const int DungeonRewardRatesKind = 42;
    private const int ReconnectionOptionsKind = 43;

    // Kind 7, the content shutdown flags: a count (short), then the shut contents (short each). The client clears its
    // flags and sets each one listed (CContentShutdownManager::FUN_140cca720, CContentShutdown::Decode,
    // contentshutdown.cpp:26), so every content not listed is on.
    public static ByteWriter ContentShutdown(IReadOnlyCollection<short> contents) {
        var pWriter = Packet.Of(SendOp.Gvg);
        pWriter.WriteInt(1);
        pWriter.WriteInt(ContentShutdownKind);
        pWriter.WriteShort((short) contents.Count);
        foreach (short content in contents) {
            pWriter.WriteShort(content);
        }

        return pWriter;
    }

    // Kind 42, the united reward boost's rates (DungeonRecordManagerCli::OnRates, dungeonrecordcli.cpp:466): float exp
    // rate, float meso rate.
    public static ByteWriter DungeonRewardRates(float expRate, float mesoRate) {
        var pWriter = Packet.Of(SendOp.Gvg);
        pWriter.WriteInt(1);
        pWriter.WriteInt(DungeonRewardRatesKind);
        pWriter.WriteFloat(expRate);
        pWriter.WriteFloat(mesoRate);

        return pWriter;
    }

    // Kind 43, the reconnection options (CReconnectionOption, 11 ints read by index): 0 on, 1 the bytes of sent packets
    // the client keeps for a reconnect, 2 the seconds after which it gives up, 7 the attempts, 8 the seconds between
    // two of them, 9 whether what it would send without a connection is dropped. The others are not known: 0.
    public static ByteWriter ReconnectionOptions(int bufferBytes, int giveUpSeconds, int attempts, int retrySeconds) {
        var pWriter = Packet.Of(SendOp.Gvg);
        pWriter.WriteInt(1);
        pWriter.WriteInt(ReconnectionOptionsKind);
        pWriter.WriteInt(1);
        pWriter.WriteInt(bufferBytes);
        pWriter.WriteInt(giveUpSeconds);
        pWriter.WriteInt();
        pWriter.WriteInt();
        pWriter.WriteInt();
        pWriter.WriteInt();
        pWriter.WriteInt(attempts);
        pWriter.WriteInt(retrySeconds);
        pWriter.WriteInt(1);
        pWriter.WriteInt();

        return pWriter;
    }
}
