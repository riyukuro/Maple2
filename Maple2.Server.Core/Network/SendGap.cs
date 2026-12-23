namespace Maple2.Server.Core.Network;

// Tells the packets of a burst after a silence from those sent as they came. A line that stands still (TCP keeps the order)
// or a client whose frame takes long sends nothing for a while and then all at once: such a packet, and what it tells of,
// may be as old as the silence. Used on the session's receive thread only.
public sealed class SendGap {
    // Shorter silences are not told from the time between two packets of a client in play (chosen here).
    public const long MinMs = 100;
    // How long after the silence its packets may still come (chosen here): never longer than the silence was.
    public const long BurstMs = 500;

    private long last = long.MinValue;
    private long start;
    private long end;

    // A packet came: the earliest time it can have been made at, which is now without a silence before it.
    public long Take(long now) {
        long before = last;
        last = now;
        if (InBurst(now)) {
            return start;
        }
        if (before == long.MinValue || now - before < MinMs) {
            return now;
        }
        start = before;
        end = now;
        return start;
    }

    private bool InBurst(long now) => end > start && now - end <= Math.Min(end - start, BurstMs);
}
