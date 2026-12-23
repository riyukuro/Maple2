namespace Maple2.Server.World.Containers;

/// <summary>
/// The account locks the game and login servers hold around a load or a save. A take returns a token and the release
/// must name it: a lock taken over after its timeout is not freed by the late release of the holder it replaced, and two
/// takes of one expired lock give it to one caller only.
/// The asker may name the take's token itself. One that got no answer in time (this server hung) then still can give the
/// lock back, whether the ask is carried out before the release, after it or never: a token released while it holds
/// nothing is spent, and an ask that comes in later with it takes nothing. Else the late ask left a lock nobody knew of,
/// which refused the account's saves and entries until it expired.
/// </summary>
public sealed class AccountLocks {
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    // How long a spent token is kept, far past the time an ask can still be on its way.
    public static readonly TimeSpan SpentKept = TimeSpan.FromMinutes(10);

    private readonly record struct Held(DateTime Taken, long Token);

    private readonly object gate = new();
    private readonly Dictionary<long, Held> held = new();
    private readonly HashSet<(long AccountId, long Token)> spent = [];
    private readonly Queue<(DateTime At, (long AccountId, long Token) Key)> spentOrder = new();
    private readonly Func<DateTime> now;
    // Seeded from the clock, so the tokens of a World run do not repeat those of the run before.
    private long nextToken = DateTime.UtcNow.Ticks;

    public AccountLocks(Func<DateTime>? now = null) {
        this.now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>
    /// The token of the take, 0 when another holder's lock has not expired. token: the asker's own for this take, 0 for
    /// one from here.
    /// </summary>
    public long Take(long accountId, long token = 0) {
        lock (gate) {
            DateTime time = now();
            if (token != 0 && spent.Contains((accountId, token))) {
                return 0; // given back before the ask came in
            }
            if (held.TryGetValue(accountId, out Held current) && time - current.Taken <= Timeout) {
                return 0;
            }
            var mine = new Held(time, token != 0 ? token : ++nextToken);
            held[accountId] = mine;
            return mine.Token;
        }
    }

    /// <summary>Frees the lock when it is still the take of this token; else the token is spent.</summary>
    public bool Release(long accountId, long token) {
        if (token == 0) {
            return false;
        }
        lock (gate) {
            if (held.TryGetValue(accountId, out Held current) && current.Token == token) {
                held.Remove(accountId);
                return true;
            }
            DateTime time = now();
            while (spentOrder.TryPeek(out (DateTime At, (long AccountId, long Token) Key) oldest) && time - oldest.At > SpentKept) {
                spent.Remove(spentOrder.Dequeue().Key);
            }
            if (spent.Add((accountId, token))) {
                spentOrder.Enqueue((time, (accountId, token)));
            }
            return false;
        }
    }
}
