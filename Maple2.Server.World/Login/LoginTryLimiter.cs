namespace Maple2.Server.World.Login;

// Failed web login tries, counted per id and per address in fixed windows. An id or an address at its limit is refused
// without its password being checked until its window ends; a right password clears the id's count (not the
// address's, which many ids may share). At most MaxTracked keys are kept: past that the expired ones go, then the
// oldest windows.
public sealed class LoginTryLimiter {
    public const int DefaultPerId = 5;
    public const int DefaultPerAddress = 20;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);
    private const int MaxTracked = 65536;

    private sealed class Window {
        public long Start;
        public int Count;
    }

    private readonly int perId;
    private readonly int perAddress;
    private readonly long windowMs;
    private readonly Func<long> nowMs;
    private readonly Dictionary<string, Window> windows = new(StringComparer.Ordinal);

    public LoginTryLimiter() : this(DefaultPerId, DefaultPerAddress, DefaultWindow, () => Environment.TickCount64) { }

    public LoginTryLimiter(int perId, int perAddress, TimeSpan window, Func<long> nowMs) {
        this.perId = perId;
        this.perAddress = perAddress;
        windowMs = (long) window.TotalMilliseconds;
        this.nowMs = nowMs;
    }

    public bool Limited(string id, string address) {
        lock (windows) {
            long now = nowMs();
            return Count(IdKey(id), now) >= perId || Count(AddressKey(address), now) >= perAddress;
        }
    }

    public void Failed(string id, string address) {
        lock (windows) {
            long now = nowMs();
            if (windows.Count >= MaxTracked) {
                Trim(now);
            }
            Add(IdKey(id), now);
            Add(AddressKey(address), now);
        }
    }

    public void Succeeded(string id) {
        lock (windows) {
            windows.Remove(IdKey(id));
        }
    }

    private static string IdKey(string id) => "i:" + id;
    private static string AddressKey(string address) => "a:" + address;

    private int Count(string key, long now) =>
        windows.TryGetValue(key, out Window? window) && now - window.Start < windowMs ? window.Count : 0;

    private void Add(string key, long now) {
        if (!windows.TryGetValue(key, out Window? window) || now - window.Start >= windowMs) {
            windows[key] = window = new Window { Start = now };
        }
        window.Count++;
    }

    private void Trim(long now) {
        foreach ((string key, Window window) in windows.ToArray()) {
            if (now - window.Start >= windowMs) {
                windows.Remove(key);
            }
        }
        if (windows.Count >= MaxTracked) {
            foreach ((string key, _) in windows.OrderBy(pair => pair.Value.Start).Take(windows.Count - MaxTracked / 2).ToArray()) {
                windows.Remove(key);
            }
        }
    }
}
