namespace Maple2.Model.Game;

// A rate limit with a burst: Burst uses at once, then one more each RefillMs. A Burst of 0 or less, or a
// RefillMs of 0 or less, takes everything. Locked: a character's sessions can use it from more than one thread.
public sealed class TokenBucket {
    public readonly int Burst;
    public readonly long RefillMs;

    private readonly object mutex = new();
    private double tokens;
    private long last = long.MinValue;

    public TokenBucket(int burst, long refillMs) {
        Burst = burst;
        RefillMs = refillMs;
        tokens = Math.Max(0, burst);
    }

    public bool Off => Burst <= 0 || RefillMs <= 0;

    // Takes one use at now (milliseconds of any steady clock). False when none is left; waitMs is then the time
    // until the next one.
    public bool TryTake(long now, out long waitMs) {
        waitMs = 0;
        if (Off) {
            return true;
        }
        lock (mutex) {
            if (last != long.MinValue && now > last) {
                tokens = Math.Min(Burst, tokens + (double) (now - last) / RefillMs);
            }
            if (last == long.MinValue || now > last) {
                last = now;
            }
            if (tokens >= 1) {
                tokens -= 1;
                return true;
            }
            waitMs = (long) Math.Ceiling((1 - tokens) * RefillMs);
            return false;
        }
    }
}
