using Maple2.Model.Game;

namespace Maple2.Server.Game.Session;

// The rate limit on this session's early copies of a movement record (ExtensionCommand.RemoteMotion). Each one is sent to
// every other player of the field that agreed on the extension, so without a limit one client could flood them all. A client
// sends at most one per record that starts and only when the next frame has no new one, 0.5 to 2 a second in play; the limit
// is chosen here, far above that. A copy over it is dropped: the record itself still comes in its UserSync or RideSync.
public partial class GameSession {
    public const int EarlyCopyBurst = 10;
    public const long EarlyCopyRefillMs = 50;

    // Lazy: test sessions are made without a constructor.
    private TokenBucket? earlyCopies;

    public bool TakesEarlyCopy(long now) =>
        LazyInitializer.EnsureInitialized(ref earlyCopies, () => new TokenBucket(EarlyCopyBurst, EarlyCopyRefillMs)).TryTake(now, out _);
}
