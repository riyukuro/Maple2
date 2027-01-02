using System.Collections.Concurrent;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;

namespace Maple2.Server.Core.Helpers;

public static class HeartbeatRules {
    // Whether a failed heartbeat of `askedChannel` still says something about the player: only while the
    // player's record names that channel. After a channel change the record names the new channel.
    public static bool StillOn(int askedChannel, int recordedChannel) {
        return askedChannel == recordedChannel;
    }

    // Whether a failed heartbeat marks the player offline. A player who is on the way to another channel has no
    // session on the old one; marking them offline for that moment would send "logged off" and then "logged in"
    // to buddies, party, guild, club and group chat members.
    public static bool MarksOffline(int askedChannel, int recordedChannel, bool leavingAskedChannel) {
        return StillOn(askedChannel, recordedChannel) && !leavingAskedChannel;
    }

    // The World server asks every session for a heartbeat this often.
    public const long IntervalMs = 30000;

    // A session is cut when nothing at all has arrived from its client for this long: three heartbeat rounds
    // (chosen here). The client only answers heartbeats; it keeps no time limit of its own for them, and an
    // answer that comes late says the client stood still for a while, not that it is gone.
    public const long SilenceLimitMs = 3 * IntervalMs;

    // The heartbeats that must have gone unanswered as well (chosen here). The time alone does not say that the
    // client is gone: when the rounds stop for a while (the World server restarts, its round is held up), a
    // client that only answers heartbeats had nothing to answer. Such a session is asked again first.
    public const int UnansweredLimit = 2;

    // Asks closer together than this count as one.
    public const long AskGapMs = IntervalMs / 2;

    // Whether the client has been silent for too long; both times in the same millisecond count.
    public static bool IsSilent(long lastReceivedMs, int unansweredAsks, long nowMs) {
        return unansweredAsks >= UnansweredLimit && nowMs - lastReceivedMs >= SilenceLimitMs;
    }

    // One heartbeat round for a session, on the login server and on a channel alike: a silent session is cut
    // (false), any other is asked.
    public static bool Ask(Session session, long nowMs) {
        // A held session has no client to ask; the hold ends by its own time.
        if (session.Held) {
            return true;
        }
        if (IsSilent(session.LastReceivedMs, session.UnansweredAsks, nowMs)) {
            session.Cut();
            return false;
        }

        session.MarkAsked(nowMs, AskGapMs);
        session.Send(RequestPacket.Heartbeat());
        return true;
    }
}

// The channel changes that are under way: who left which channel, and when. An entry counts for as long as the
// migration token is valid; after that the player can no longer arrive, and a failed heartbeat counts again.
public class MigrationTracker {
    // How long a move's token can be used. The original client tries the target server at 0, 10, ... 50 s
    // (CSceneStateMove::OnUpdate, scenestatemove.cpp; CSceneStateMulti::OnUpdate after a character select); a move
    // between game servers then takes the address it left (CNetworkService::RestoreServerAddress) for a second round
    // with the same token, whose last try is at 110 s. 30 s ended the token of a player whose connect took longer.
    public static readonly TimeSpan TokenLifetime = TimeSpan.FromSeconds(120);

    private readonly TimeSpan lifetime;
    private readonly TimeSpan arrivalLifetime;
    private readonly TimeSpan loadLifetime;
    private readonly ConcurrentDictionary<long, (int Channel, int To, DateTime At)> leaving = new();
    // Who was let in on which channel (the token was used) and is not in that channel's list of sessions for sure yet.
    private readonly ConcurrentDictionary<long, Arrival> arriving = new();

    // A session that was let in on Channel and still loads there: the record does not name it yet.
    public readonly record struct Arrival(long AccountId, long CharacterId, int Channel, DateTime At);

    // lifetime: of a move (the token's); arrival: of a login on the target that is not listed yet, the same if unset;
    // load: how long a listed session may load until its record is written, as long as arrival if unset.
    public MigrationTracker(TimeSpan lifetime, TimeSpan? arrival = null, TimeSpan? load = null) {
        this.lifetime = lifetime;
        arrivalLifetime = arrival ?? lifetime;
        loadLifetime = load ?? arrivalLifetime;
    }

    // A move inside one channel (toChannel == fromChannel) is not noted: the player's session stays on that
    // channel, so a miss there means what it always means.
    public void Begin(long characterId, int fromChannel, int toChannel, DateTime now) {
        if (characterId == 0 || fromChannel == toChannel) {
            return;
        }

        leaving[characterId] = (fromChannel, toChannel, now);
    }

    // The channel change is over: the record's channel was written (the login on the new channel, or a logout).
    public void End(long characterId) {
        leaving.TryRemove(characterId, out _);
    }

    public int Count => leaving.Count;

    // The token of a move to `channel` was used. Until the channel has the answer and lists the session, no channel
    // knows of it: a kick finds nobody, and yet somebody is about to play.
    public Arrival Arrive(long characterId, int channel, DateTime now, long accountId = 0) {
        return arriving[characterId] = new Arrival(accountId, characterId, channel, now);
    }

    // The login on `channel` was written, so its session is listed there. Another channel's write (the session that
    // left, a logout) says nothing about the arrival.
    public void Arrived(long characterId, int channel) {
        if (arriving.TryGetValue(characterId, out Arrival entry) && entry.Channel == channel) {
            EndArrival(entry);
        }
    }

    // This arrival is over (its session was ended, or its channel never had one). A later one of the character stays.
    public void EndArrival(Arrival arrival) {
        arriving.TryRemove(new KeyValuePair<long, Arrival>(arrival.CharacterId, arrival));
    }

    // It may not be listed on its channel yet.
    public bool IsArriving(long characterId, DateTime now) => ArrivalOf(characterId, now) is { } entry && now - entry.At < arrivalLifetime;

    public Arrival? ArrivalOf(long characterId, DateTime now) {
        if (!arriving.TryGetValue(characterId, out Arrival entry)) {
            return null;
        }
        if (now < entry.At || now - entry.At >= loadLifetime) {
            EndArrival(entry);
            return null;
        }
        return entry;
    }

    // The latest arrival of any character of the account.
    public Arrival? ArrivalOfAccount(long accountId, DateTime now) {
        Arrival? latest = null;
        foreach (Arrival entry in ArrivalsOfAccount(accountId, now)) {
            if (latest == null || entry.At > latest.Value.At) {
                latest = entry;
            }
        }
        return latest;
    }

    // The arrivals of all characters of the account: one can wait for the end of another.
    public List<Arrival> ArrivalsOfAccount(long accountId, DateTime now) {
        var found = new List<Arrival>();
        if (accountId == 0) {
            return found;
        }
        foreach ((long characterId, Arrival entry) in arriving) {
            if (entry.AccountId == accountId && ArrivalOf(characterId, now) is { } live) {
                found.Add(live);
            }
        }
        return found;
    }

    // Longer than a session's close takes. A call that never comes back holds up the account's entries no longer.
    private static readonly TimeSpan EndingLifetime = TimeSpan.FromMinutes(5);

    // The ends of an account's sessions that an entry asked for and that still run.
    private readonly ConcurrentDictionary<long, Task> ending = new();

    /// <summary>
    /// Adds an end to the account's: the returned task is over when this one and all earlier ones are. Not for two
    /// callers of one account at a time.
    /// </summary>
    public Task Ends(long accountId, Task end) {
        Task all = Task.WhenAny(Task.WhenAll(ending.GetValueOrDefault(accountId, Task.CompletedTask), end), Task.Delay(EndingLifetime));
        ending[accountId] = all;
        all.ContinueWith(_ => ending.TryRemove(new KeyValuePair<long, Task>(accountId, all)), TaskScheduler.Default);
        return all;
    }

    public bool IsEnding(long accountId) => ending.ContainsKey(accountId);

    // The entry of each account that waits for the end of an earlier session and has no answer yet: no channel knows
    // it, so nothing can end it there.
    private readonly ConcurrentDictionary<long, object> waiting = new();

    /// <summary>An entry of the account starts to wait. One that waited before it is refused.</summary>
    public object BeginWait(long accountId) => waiting[accountId] = new object();

    /// <summary>The entry has waited. False: it was refused meanwhile and must not be let in.</summary>
    public bool EndWait(long accountId, object wait) => waiting.TryRemove(new KeyValuePair<long, object>(accountId, wait));

    /// <summary>A later login or entry of the account came, or its session was ended: an entry that still waits is refused.</summary>
    public void RefuseWaiting(long accountId) => waiting.TryRemove(accountId, out _);

    // True while the player is on the way out of `channel`. An entry of another channel says nothing: the
    // player has arrived and the record names the new channel.
    public bool IsLeaving(long characterId, int channel, DateTime now) {
        return Current(characterId, now) is { } entry && entry.Channel == channel;
    }

    // The channel a player on the way out of `channel` goes to, -1 for none. The session there can be loaded
    // (and play) before its login writes the record's channel.
    public int TargetOf(long characterId, int channel, DateTime now) {
        return Current(characterId, now) is { } entry && entry.Channel == channel ? entry.To : -1;
    }

    private (int Channel, int To, DateTime At)? Current(long characterId, DateTime now) {
        if (!leaving.TryGetValue(characterId, out (int Channel, int To, DateTime At) entry)) {
            return null;
        }

        if (now < entry.At || now - entry.At >= lifetime) {
            leaving.TryRemove(characterId, out _);
            return null;
        }

        return entry;
    }
}
