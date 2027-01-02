using Maple2.Server.Core.Rates;

namespace Maple2.Server.Game.Session;

public sealed partial class GameSession {
    /// <summary>The server's rates of this moment (GameServer.SetRates).</summary>
    internal RateSet Rates => server?.RatesNow ?? RateSet.One;

    /// <summary>The whole plan, and the World's clock.</summary>
    internal (RatePlan Plan, DateTimeOffset Now) ServerRates() => server?.RatesSeen() ?? (RatePlan.One, DateTimeOffset.UtcNow);
}
