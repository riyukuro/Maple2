namespace Maple2.Server.Core.Network;

// Limits the log lines of refused entries of one server: so many a minute, whoever they come from. Tokens are free to
// make up, so a client that sends them in a loop would write a line for each. The first line of a later minute says how
// many were left out.
public sealed class RefusalLogLimiter {
    public const int Lines = 20;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);

    private readonly object mutex = new();
    private DateTime since = DateTime.MinValue;
    private int written;
    private int held;

    // True when this refusal gets its line. `leftOut` is the number of refusals without one since the last line.
    public bool ShouldLog(DateTime now, out int leftOut) {
        lock (mutex) {
            leftOut = 0;
            if (now - since >= Interval) {
                since = now;
                written = 0;
            }
            if (written >= Lines) {
                held++;
                return false;
            }
            written++;
            leftOut = held;
            held = 0;
            return true;
        }
    }
}
