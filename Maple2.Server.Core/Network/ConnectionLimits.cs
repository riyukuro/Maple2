using System.Net;
using Maple2.Server.Core.Helpers;

namespace Maple2.Server.Core.Network;

// How many connections a server keeps open: in total, from one address (AddressKey), and from one
// address without a login. 0 is no limit.
public sealed class ConnectionLimits(int total, int perAddress, int waitingPerAddress) {
    private readonly object mutex = new();
    private readonly Dictionary<string, HashSet<Session>> open = [];
    private int count;

    public int Count {
        get {
            lock (mutex) return count;
        }
    }

    // The limit that refuses one more connection from this address, or null when it may stay.
    public string? Refuses(IPAddress? address) {
        lock (mutex) {
            if (total > 0 && count >= total) {
                return $"{total} connections";
            }
            if (!open.TryGetValue(AddressKey.Of(address), out HashSet<Session>? sessions)) {
                return null;
            }
            if (perAddress > 0 && sessions.Count >= perAddress) {
                return $"{perAddress} connections of one address";
            }
            if (waitingPerAddress > 0 && sessions.Count(session => session.WaitsForLogin) >= waitingPerAddress) {
                return $"{waitingPerAddress} connections of one address without a login";
            }
            return null;
        }
    }

    // Counts a session until it ends. Before its start, so that it cannot end first.
    public void Add(Session session) {
        lock (mutex) {
            string source = AddressKey.Of(session.RemoteAddress);
            if (!open.TryGetValue(source, out HashSet<Session>? sessions)) {
                open[source] = sessions = [];
            }
            if (sessions.Add(session)) {
                count++;
            }
        }
        session.Ended = Remove;
    }

    private void Remove(Session session) {
        lock (mutex) {
            string source = AddressKey.Of(session.RemoteAddress);
            if (!open.TryGetValue(source, out HashSet<Session>? sessions) || !sessions.Remove(session)) {
                return;
            }
            count--;
            if (sessions.Count == 0) {
                open.Remove(source);
            }
        }
    }
}
