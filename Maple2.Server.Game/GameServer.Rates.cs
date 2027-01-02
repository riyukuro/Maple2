using System.Globalization;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game;

// The server's rates as the World told them (ServerRates there). A client that agreed on the extension ServerRates gets
// the extension's command; any other one a notice when the rates of the moment change, and at its entry when they are not
// 1x. A server whose rates nobody ever changed sends those nothing.
public partial class GameServer {
    // The World's plan, how far its clock is ahead of this one, and the rates the players were told last.
    private sealed record RatesHeld(RatePlan Plan, TimeSpan Ahead, RateSet Told);

    private static readonly RatesHeld NoRates = new(RatePlan.One, TimeSpan.Zero, RateSet.One);

    // Made on first use: a test's server is uninitialized.
    private object? ratesMutex;
    private object RatesMutex => LazyInitializer.EnsureInitialized(ref ratesMutex, () => new object())!;
    private volatile RatesHeld? ratesHeld;

    /// <summary>The rates of this moment.</summary>
    public RateSet RatesNow {
        get {
            RatesHeld held = ratesHeld ?? NoRates;
            return held.Plan.Event == null ? held.Plan.Always : held.Plan.At(DateTimeOffset.UtcNow + held.Ahead);
        }
    }

    // The sessions are told under the lock, as an entry is, so that the newest rates are also the last ones each gets.
    public void SetRates(RatesState state) {
        lock (RatesMutex) {
            RatesHeld before = ratesHeld ?? NoRates;
            DateTimeOffset now = DateTimeOffset.FromUnixTimeMilliseconds(state.Now);
            RatePlan plan = RatesWire.Plan(state);
            RateSet current = plan.At(now);
            ratesHeld = new RatesHeld(plan, now - DateTimeOffset.UtcNow, current);
            bool turned = current != before.Told;
            // The World says them again to a channel it lost and found.
            if (!turned && plan == before.Plan) {
                return;
            }
            foreach (GameSession session in GetSessions()) {
                // A session is listed from its connection, before its player is loaded: its entry tells it.
                if (session.Player is null) {
                    continue;
                }
                if (session.Extensions.Has(ServerExtension.ServerRates)) {
                    session.Send(ServerRatesPacket.State(plan, now, MayChangeRates(session)));
                } else if (turned) {
                    session.Send(RatesNotice(plan, now));
                }
            }
        }
    }

    // At the end of a session's entry.
    internal void RatesAtEntry(GameSession session) {
        lock (RatesMutex) {
            (RatePlan plan, DateTimeOffset now) = RatesSeen();
            if (session.Extensions.Has(ServerExtension.ServerRates)) {
                session.Send(ServerRatesPacket.State(plan, now, MayChangeRates(session)));
            } else if (!plan.At(now).IsOne) {
                session.Send(RatesNotice(plan, now, NoticePacket.Flags.Message));
            }
        }
    }

    /// <summary>The plan and the World's clock.</summary>
    internal (RatePlan Plan, DateTimeOffset Now) RatesSeen() {
        RatesHeld held = ratesHeld ?? NoRates;
        return (held.Plan, DateTimeOffset.UtcNow + held.Ahead);
    }

    internal static bool MayChangeRates(GameSession session) => session.Player.AdminPermissions.HasFlag(AdminPermissions.Admin);

    private static ByteWriter RatesNotice(RatePlan plan, DateTimeOffset now, NoticePacket.Flags flags = NoticePacket.Flags.Message | NoticePacket.Flags.Banner) =>
        NoticePacket.Notice(flags, new InterfaceText(RatesText(plan, now)), 10000);

    internal static string RatesText(RatePlan plan, DateTimeOffset now) {
        RateSet rates = plan.At(now);
        if (rates.IsOne) {
            return "Server rates are back to normal (1x).";
        }
        var raised = new List<string>();
        foreach ((string name, int percent) in new[] { ("monster exp", rates.KillExp), ("quest exp", rates.QuestExp), ("mesos", rates.Meso), ("drops", rates.Drop) }) {
            if (percent != RateSet.ONE) {
                raised.Add($"{name} {RateSet.Times(percent)}");
            }
        }
        string until = plan.Runs(now) ? $" until {plan.Event!.End.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)} (server time)" : "";
        return $"Server rates: {string.Join(", ", raised)}{until}.";
    }
}
