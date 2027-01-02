using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;

namespace Maple2.Server.Game.Packets;

// The server's rates for a client that agreed on the extension ServerRates (ExtensionCommand.ServerRates).
public static class ServerRatesPacket {
    public static ByteWriter State(RatePlan plan, DateTimeOffset now, bool mayChange) => Plan(Of(0), plan, now, mayChange);

    public static ByteWriter Open(RatePlan plan, DateTimeOffset now, bool mayChange) => Plan(Of(1), plan, now, mayChange);

    public static ByteWriter Answer(bool done, string message, RatePlan plan, DateTimeOffset now, bool mayChange) {
        ByteWriter pWriter = Of(2);
        pWriter.WriteBool(done);
        pWriter.WriteUnicodeString(message);
        return Plan(pWriter, plan, now, mayChange);
    }

    private static ByteWriter Of(byte kind) {
        var pWriter = Packet.Of(SendOp.Extension);
        pWriter.Write<ExtensionCommand>(ExtensionCommand.ServerRates);
        pWriter.WriteByte(kind);
        return pWriter;
    }

    private static ByteWriter Plan(ByteWriter pWriter, RatePlan plan, DateTimeOffset now, bool mayChange) {
        pWriter.WriteBool(mayChange);
        Write(pWriter, plan.Always);
        pWriter.WriteBool(plan.Event != null);
        if (plan.Event != null) {
            Write(pWriter, plan.Event.Rates);
        }
        pWriter.WriteLong(now.ToUnixTimeSeconds());
        pWriter.WriteLong(plan.Event?.Start.ToUnixTimeSeconds() ?? 0);
        pWriter.WriteLong(plan.Event?.End.ToUnixTimeSeconds() ?? 0);
        Write(pWriter, plan.At(now));
        return pWriter;
    }

    private static void Write(ByteWriter pWriter, in RateSet rates) {
        pWriter.WriteInt(rates.KillExp);
        pWriter.WriteInt(rates.QuestExp);
        pWriter.WriteInt(rates.Meso);
        pWriter.WriteInt(rates.Drop);
    }
}
