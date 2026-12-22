using Maple2.Server.Core.Constants;

namespace Maple2.Server.Core.Network;

/// <summary>
/// The refused resumes of each client address (AddressKey), counted in fixed windows as the wrong passwords are
/// (LoginTryLimiter, the same number per address). Over it every resume from there is refused unchecked until its
/// window ends; the ordinary login stays open. A resume that succeeds is not counted.
/// </summary>
public sealed class ResumeTryLimiter {
    private const int MAX_TRACKED = 65536;
    private static readonly long WindowMs = (long) TimeSpan.FromMinutes(5).TotalMilliseconds;

    private readonly int limit;
    private readonly Func<long> nowMs;
    private readonly Dictionary<string, (long Start, int Count)> windows = new(StringComparer.Ordinal);

    public ResumeTryLimiter() : this(Target.LoginTriesPerAddress, () => Environment.TickCount64) { }

    /// <param name="limit">0: no limit.</param>
    public ResumeTryLimiter(int limit, Func<long> nowMs) {
        this.limit = limit;
        this.nowMs = nowMs;
    }

    public bool Allows(string address) {
        lock (windows) {
            return limit <= 0 || !windows.TryGetValue(address, out (long Start, int Count) window)
                || nowMs() - window.Start >= WindowMs || window.Count < limit;
        }
    }

    public void Refused(string address) {
        if (limit <= 0) {
            return;
        }
        lock (windows) {
            long now = nowMs();
            if (windows.TryGetValue(address, out (long Start, int Count) window) && now - window.Start < WindowMs) {
                windows[address] = (window.Start, window.Count + 1);
                return;
            }
            if (windows.Count >= MAX_TRACKED) {
                Trim(now);
            }
            windows[address] = (now, 1);
        }
    }

    private void Trim(long now) {
        foreach ((string key, (long start, _)) in windows.ToArray()) {
            if (now - start >= WindowMs) {
                windows.Remove(key);
            }
        }
        if (windows.Count >= MAX_TRACKED) {
            foreach ((string key, _) in windows.OrderBy(pair => pair.Value.Start).Take(windows.Count - MAX_TRACKED / 2).ToArray()) {
                windows.Remove(key);
            }
        }
    }
}
