using System.Security.Cryptography;
using System.Text;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.World.Login;

// The tries of both logins (the login dialog's password and the web login's), counted in fixed windows per id from one
// address, per id from all addresses and per address. A try counts when it starts, so many at once cannot pass a limit
// together, and a right password takes it back, from the window it was counted in: the check may end seconds later. A
// try over a limit is refused without its password being checked until that window ends.
//
// The tight limit is the id's from one address: tries from elsewhere cannot lock a player out with a few wrong
// passwords, as one per-id count would let anyone who knows the id do. The id's count from all addresses is higher and
// caps tries spread over many addresses; an address the id logged in from lately is not held by it, so those tries
// do not keep the player out either. The address's count is high enough for several players behind one address. A right
// password clears the id's counts from all addresses and from its own address, not the address's own count.
//
// The logins with a planned restart's note (ReturnLogin) have a count of their own per address, as high and as long as
// the passwords'. Only refused notes count there: after a restart a household or a whole group comes back from one
// address at the same moment, with good ones. A note is a signature, so there is nothing to guess and the count only
// bounds the work; refused ones at the same moment may pass it by as many as are under way.
//
// The accounts made from one address are counted the same way, over a longer window. At most MaxTracked keys are kept
// per table: past that the expired ones go, then the oldest windows.
public sealed class LoginTryLimiter {
    public const int DefaultPerIdAddress = 10;
    public const int DefaultPerId = 60;
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan NewAccountWindow = TimeSpan.FromHours(24);
    private static readonly TimeSpan KnownFor = TimeSpan.FromDays(7);
    private const int MaxTracked = 65536;
    private const int MaxIdLength = 64;

    private sealed class Window {
        public long Start;
        public int Count;
    }

    private readonly int perIdAddress;
    private readonly int perId;
    private readonly int perAddress;
    private readonly int newAccounts;
    private readonly long windowMs;
    private readonly Func<long> nowMs;
    private readonly Dictionary<string, Window> windows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Window> accounts = new(StringComparer.Ordinal);
    // The pair keys of the last right passwords; Start is the time of the login.
    private readonly Dictionary<string, Window> known = new(StringComparer.Ordinal);

    public LoginTryLimiter() : this(DefaultPerIdAddress, DefaultPerId, Target.LoginTriesPerAddress, DefaultWindow,
        () => Environment.TickCount64, Target.NewAccountsPerAddress) { }

    // perAddress 0: no count per address; newAccounts 0: any number of new accounts.
    public LoginTryLimiter(int perIdAddress, int perId, int perAddress, TimeSpan window, Func<long> nowMs, int newAccounts = 0) {
        this.perIdAddress = perIdAddress;
        this.perId = perId;
        this.perAddress = perAddress;
        this.newAccounts = newAccounts;
        windowMs = (long) window.TotalMilliseconds;
        this.nowMs = nowMs;
    }

    public bool CountsAddresses => perAddress > 0;

    // Counts a try; false (and not counted) when it is over a limit. A try that started ends with Succeeded for a right
    // password, with Cancel when nothing was checked, and stays counted otherwise. at: what both take, its time.
    public bool TryStart(string id, string address, out long at) {
        id = Short(id);
        string pair = PairKey(id, address);
        lock (windows) {
            long now = at = nowMs();
            if (Count(windows, pair, now, windowMs) >= perIdAddress
                || (perAddress > 0 && Count(windows, AddressKey(address), now, windowMs) >= perAddress)
                || (Count(windows, IdKey(id), now, windowMs) >= perId && Count(known, pair, now, (long) KnownFor.TotalMilliseconds) == 0)) {
                return false;
            }
            Add(windows, pair, now, windowMs);
            Add(windows, IdKey(id), now, windowMs);
            Add(windows, AddressKey(address), now, windowMs);
            return true;
        }
    }

    public void Succeeded(string id, string address, long at) {
        id = Short(id);
        string pair = PairKey(id, address);
        lock (windows) {
            windows.Remove(IdKey(id));
            windows.Remove(pair);
            TakeBack(windows, AddressKey(address), at);
            known.Remove(pair);
            Add(known, pair, nowMs(), (long) KnownFor.TotalMilliseconds);
        }
    }

    public void Cancel(string id, string address, long at) {
        id = Short(id);
        lock (windows) {
            TakeBack(windows, PairKey(id, address), at);
            TakeBack(windows, IdKey(id), at);
            TakeBack(windows, AddressKey(address), at);
        }
    }

    // Whether a login with a note is looked at; false once the address had its number of refused ones.
    public bool MayReturn(string address) {
        if (perAddress <= 0) {
            return true;
        }
        lock (windows) {
            return Count(windows, ReturnKey(address), nowMs(), windowMs) < perAddress;
        }
    }

    // A login's note was none, or not good any more.
    public void ReturnRefused(string address) {
        if (perAddress <= 0) {
            return;
        }
        lock (windows) {
            Add(windows, ReturnKey(address), nowMs(), windowMs);
        }
    }

    // Counts a new account from the address; false (and not counted) when the address made its number of them already.
    public bool TryNewAccount(string address, out long at) {
        at = nowMs();
        if (newAccounts <= 0) {
            return true;
        }
        lock (windows) {
            long now = at = nowMs();
            if (Count(accounts, address, now, (long) NewAccountWindow.TotalMilliseconds) >= newAccounts) {
                return false;
            }
            Add(accounts, address, now, (long) NewAccountWindow.TotalMilliseconds);
            return true;
        }
    }

    // The account of TryNewAccount was not made.
    public void CancelNewAccount(string address, long at) {
        lock (windows) {
            TakeBack(accounts, address, at);
        }
    }

    // A client may send an id of any length; the tables hold a long one by its hash.
    private static string Short(string id) =>
        id.Length <= MaxIdLength ? id : "#" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)));

    private static string IdKey(string id) => "i:" + id;
    // An address cannot hold a newline, so the pair key is never another id's.
    private static string PairKey(string id, string address) => "p:" + address + "\n" + id;
    private static string AddressKey(string address) => "a:" + address;
    private static string ReturnKey(string address) => "r:" + address;

    private static int Count(Dictionary<string, Window> table, string key, long now, long length) =>
        table.TryGetValue(key, out Window? window) && now - window.Start < length ? window.Count : 0;

    private static void Add(Dictionary<string, Window> table, string key, long now, long length) {
        if (!table.TryGetValue(key, out Window? window) || now - window.Start >= length) {
            if (window == null && table.Count >= MaxTracked) {
                Trim(table, now, length);
            }
            table[key] = window = new Window { Start = now };
        }
        window.Count++;
    }

    // at: when it was counted. A window that began later does not hold it.
    private static void TakeBack(Dictionary<string, Window> table, string key, long at) {
        if (table.TryGetValue(key, out Window? window) && window.Start <= at && window.Count > 0) {
            window.Count--;
        }
    }

    private static void Trim(Dictionary<string, Window> table, long now, long length) {
        foreach ((string key, Window window) in table.ToArray()) {
            if (now - window.Start >= length) {
                table.Remove(key);
            }
        }
        if (table.Count >= MaxTracked) {
            foreach ((string key, _) in table.OrderBy(pair => pair.Value.Start).Take(table.Count - MaxTracked / 2).ToArray()) {
                table.Remove(key);
            }
        }
    }
}
