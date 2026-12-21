using System.Collections.Concurrent;
using System.Security.Cryptography;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.World.Login;

// The one-use login tickets the web login gives out (GlobalService.IssueTicket) and a ticket login takes
// (GlobalService.Login). A ticket is 32 random bytes after ResponseLoginData.TicketPrefix, belongs to one account and
// is gone after its first use or when it expires. Only the world keeps them: a restart ends every open ticket.
public sealed class LoginTickets {
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromSeconds(60);
    private const int PruneAbove = 1024;

    private readonly record struct Entry(long AccountId, long ExpiresMs);

    private readonly ConcurrentDictionary<string, Entry> tickets = new(StringComparer.Ordinal);
    private readonly long lifetimeMs;
    private readonly Func<long> nowMs;

    public LoginTickets() : this(DefaultLifetime, () => Environment.TickCount64) { }

    public LoginTickets(TimeSpan lifetime, Func<long> nowMs) {
        lifetimeMs = (long) lifetime.TotalMilliseconds;
        this.nowMs = nowMs;
    }

    public int Count => tickets.Count;

    public string Issue(long accountId) {
        long now = nowMs();
        if (tickets.Count > PruneAbove) {
            foreach ((string key, Entry entry) in tickets) {
                if (entry.ExpiresMs <= now) {
                    tickets.TryRemove(key, out _);
                }
            }
        }
        string ticket = ResponseLoginData.TicketPrefix + Base64Url(RandomNumberGenerator.GetBytes(32));
        tickets[ticket] = new Entry(accountId, now + lifetimeMs);
        return ticket;
    }

    // The ticket's account, once: the ticket is removed whether it was still valid or had expired.
    public bool TryConsume(string ticket, out long accountId) {
        accountId = 0;
        if (!tickets.TryRemove(ticket, out Entry entry) || entry.ExpiresMs <= nowMs()) {
            return false;
        }
        accountId = entry.AccountId;
        return true;
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
