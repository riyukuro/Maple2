namespace Maple2.Server.World.Login;

// Failed web login tries, counted in fixed windows per id from one address, per id from all addresses and per address.
// A try over any of the three limits is refused without its password being checked until that window ends. The tight
// limit is the id's from one address: tries from elsewhere cannot lock a player out with a few wrong passwords, as one
// per-id count would let anyone who knows the id do. The id's count from all addresses is higher and caps tries spread
// over many addresses. A right password clears the id's counts from all addresses and from its own address (not the
// address's own count, which many ids may share). At most MaxTracked keys are kept: past that the expired ones go, then
// the oldest windows.
public sealed class LoginTryLimiter {
    public const int DefaultPerIdAddress = 5;
    public const int DefaultPerId = 30;
    public const int DefaultPerAddress = 20;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);
    private const int MaxTracked = 65536;

    private sealed class Window {
        public long Start;
        public int Count;
    }

    private readonly int perIdAddress;
    private readonly int perId;
    private readonly int perAddress;
    private readonly long windowMs;
    private readonly Func<long> nowMs;
    private readonly Dictionary<string, Window> windows = new(StringComparer.Ordinal);

    public LoginTryLimiter() : this(DefaultPerIdAddress, DefaultPerId, DefaultPerAddress, DefaultWindow, () => Environment.TickCount64) { }

    public LoginTryLimiter(int perIdAddress, int perId, int perAddress, TimeSpan window, Func<long> nowMs) {
        this.perIdAddress = perIdAddress;
        this.perId = perId;
        this.perAddress = perAddress;
        windowMs = (long) window.TotalMilliseconds;
        this.nowMs = nowMs;
    }

    public bool Limited(string id, string address) {
        lock (windows) {
            long now = nowMs();
            return Count(PairKey(id, address), now) >= perIdAddress || Count(IdKey(id), now) >= perId
                || Count(AddressKey(address), now) >= perAddress;
        }
    }

    public void Failed(string id, string address) {
        lock (windows) {
            long now = nowMs();
            if (windows.Count >= MaxTracked) {
                Trim(now);
            }
            Add(PairKey(id, address), now);
            Add(IdKey(id), now);
            Add(AddressKey(address), now);
        }
    }

    public void Succeeded(string id, string address) {
        lock (windows) {
            windows.Remove(IdKey(id));
            windows.Remove(PairKey(id, address));
        }
    }

    private static string IdKey(string id) => "i:" + id;
    // An address cannot hold a newline, so the pair key is never another id's.
    private static string PairKey(string id, string address) => "p:" + address + "\n" + id;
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
