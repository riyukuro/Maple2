using Maple2.Model.Game;
using Maple2.Server.Core.Rates;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Session;

public sealed partial class GameSession {
    /// <summary>The server's rates of this moment (GameServer.SetRates).</summary>
    internal RateSet Rates => server?.RatesNow ?? RateSet.One;

    /// <summary>The whole plan, and the World's clock.</summary>
    internal (RatePlan Plan, DateTimeOffset Now) ServerRates() => server?.RatesSeen() ?? (RatePlan.One, DateTimeOffset.UtcNow);

    // Lazy: test sessions are made without a constructor.
    private TokenBucket? ratesRequests;

    /// <summary>Whether one more request of the rates window is taken now.</summary>
    internal bool TakesRatesRequest(long now) =>
        LazyInitializer.EnsureInitialized(ref ratesRequests, () => new TokenBucket(ServerRatesRequest.BURST, ServerRatesRequest.REFILL_MS)).TryTake(now, out _);
}
