using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Serilog;

namespace Maple2.Server.Game.Util;

// A change of the server's rates from the client's window (ExtensionCommand.ServerRates). Each request is checked here
// for the right to make it, and by the World for its numbers and times, as the rates command's are.
internal static class ServerRatesRequest {
    // The command, the kind, the action, four rates and two times.
    public const int SIZE = 1 + 1 + 1 + 4 * 4 + 2 * 8;
    // A session's requests: this many at once, then one more each REFILL_MS. Over it a request is dropped, before the
    // right is looked at: each one is a call to the World, or a line in the log.
    public const int BURST = 10;
    public const long REFILL_MS = 1000;

    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(ServerRatesRequest));

    public static void Take(GameSession session, IByteReader packet) {
        if (!session.Extensions.Has(ServerExtension.ServerRates) || session.Player is null || packet.Available != SIZE) {
            return;
        }
        packet.Read<ExtensionCommand>();
        if (packet.ReadByte() != 0 || !session.TakesRatesRequest(Environment.TickCount64)) {
            return;
        }
        if (!GameServer.MayChangeRates(session)) {
            Logger.Warning("Rates asked for by {Character}, who is no admin", session.CharacterId);
            return;
        }
        var request = new AdminRequest.Types.Rates {
            Action = packet.ReadByte(),
            Numbers = RatesWire.Numbers(new RateSet(packet.ReadInt(), packet.ReadInt(), packet.ReadInt(), packet.ReadInt())),
            Start = packet.ReadLong(),
            End = packet.ReadLong(),
        };
        Ask(session, request);
    }

    private static void Ask(GameSession session, AdminRequest.Types.Rates request) {
        bool done;
        string message;
        (RatePlan plan, DateTimeOffset now) = session.ServerRates();
        try {
            AdminResponse response = session.World.Admin(new AdminRequest { RequesterId = session.CharacterId, Rates = request });
            done = response.Error == 0;
            message = response.Message.TrimEnd();
            if (response.Rates != null) {
                plan = RatesWire.Plan(response.Rates);
                now = DateTimeOffset.FromUnixTimeMilliseconds(response.Rates.Now);
            }
        } catch (Exception ex) {
            Logger.Error(ex, "Rates: the World did not answer");
            done = false;
            message = "The World server did not answer.";
        }
        session.Send(ServerRatesPacket.Answer(done, message, plan, now, mayChange: true));
    }
}
