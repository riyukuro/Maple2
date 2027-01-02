using System.Data.Common;
using System.Security.Cryptography;
using Maple2.Server.Core.Network;
using Maple2.Server.Global.Service;
using Serilog;

namespace Maple2.Server.World.Restart;

/// <summary>Where a plan's row is kept over the restart (server-info).</summary>
public interface IRestartStore {
    IEnumerable<(string Key, DateTime Expiry)> Load();
    void Store(string key, DateTime expiry);
    void Delete(string key);
}

/// <summary>An announced restart. Due and Down are only ever replaced together (a moved restart is the same plan).</summary>
public sealed record RestartPlan(byte[] Id, DateTimeOffset Due, TimeSpan Down, string Reason);

/// <summary>
/// The planned restart (the GM restart command): one at a time, kept by the World. At its time the World closes the
/// login and the channels send their players away; whoever had a note of the plan comes back with it after the
/// restart (ReturnProof, the MS2Godot client's docs/planned-restarts.md). Of a plan one server-info row is stored,
/// until the first login after the restart: its id, the public key its notes are checked with, the key the server
/// proves itself with, and when it ends. From that login on only this World's memory takes the notes: what it counts
/// of them no other start could know. Without a restart command nothing is stored, made or timed.
/// </summary>
public sealed class RestartPlans : IDisposable {
    /// <summary>How long after the time the server was expected back the notes of a plan are still taken, and after the
    /// World's start, whichever ends first: a World that is up long before that time does not leave them good for hours.</summary>
    public static readonly TimeSpan Late = TimeSpan.FromHours(1);
    /// <summary>The character lists one note opens, and its logins of both kinds: a connection lost on the way in may
    /// come back, and a full server may be asked again.</summary>
    public const int MAX_ENTRIES = 3;
    public const int MAX_LOGINS = 20;
    public const int MAX_MINUTES = 24 * 60;
    public const int MAX_DOWN_MINUTES = 12 * 60;
    public const int MAX_REASON = 200;

    private const string KEY = "Return-";
    private const byte ENTRY = 2;

    private sealed class Keys(byte[] id, ECDsa? noteKey, byte[] notePublic, byte[] serverPrivate) : IDisposable {
        public readonly byte[] Id = id;
        // The half that makes notes: never stored, so a plan of before this start gives none.
        public readonly ECDsa? NoteKey = noteKey;
        public readonly byte[] NotePublic = notePublic;
        // As bytes: a key object is not for several threads, and the proofs are signed outside the lock.
        public readonly byte[] ServerPrivate = serverPrivate;
        public readonly byte[] ServerPublic = PublicOf(serverPrivate);
        public DateTimeOffset Expiry;
        public readonly Dictionary<string, (int Logins, int Entries)> Used = new();
        // The accounts that logged in themselves since the restart.
        public readonly HashSet<long> Ended = [];
        public bool RowGone;

        public string Row => KEY + Convert.ToHexString([.. Id, .. NotePublic, .. ServerPrivate]);

        public void Dispose() => NoteKey?.Dispose();

        private static byte[] PublicOf(byte[] serverPrivate) {
            using ECDsa key = ReturnProof.FromPrivate(serverPrivate);
            return ReturnProof.PublicKey(key);
        }
    }

    private readonly object mutex = new();
    private readonly IRestartStore store;
    private readonly TimeProvider clock;
    private readonly Dictionary<string, Keys> plans = new();
    private readonly ILogger logger = Log.ForContext<RestartPlans>();
    private ITimer? timer;
    private RestartPlan? current;
    private bool closed;
    private bool disposed;

    /// <summary>The plan's time has come: the login is closed already. Called outside the lock.</summary>
    public event Action<RestartPlan>? Due;
    /// <summary>The announced plan ended by itself, an hour after the server was expected back: nobody restarted it,
    /// and the login is open again. Called outside the lock.</summary>
    public event Action? Over;

    public RestartPlans(IRestartStore store, TimeProvider? clock = null) {
        this.store = store;
        this.clock = clock ?? TimeProvider.System;
        (string Key, DateTime Expiry)[] rows = [];
        try {
            rows = store.Load().ToArray();
        } catch (Exception ex) {
            logger.Error("The notes of the last restart cannot be read ({Error}): its players log in themselves", Kind(ex));
        }
        foreach ((string row, DateTime expiry) in rows) {
            Keys? plan = Read(row);
            if (plan == null || expiry <= Now.UtcDateTime) {
                plan?.Dispose();
                Delete(row);
                continue;
            }
            var end = new DateTimeOffset(DateTime.SpecifyKind(expiry, DateTimeKind.Utc));
            plan.Expiry = end < Now + Late ? end : Now + Late;
            plans[Convert.ToHexString(plan.Id)] = plan;
        }
        lock (mutex) {
            Arm();
        }
    }

    private DateTimeOffset Now => clock.GetUtcNow();

    /// <summary>The announced restart, also while the server is down for it.</summary>
    public (RestartPlan? Plan, bool Closed) Current {
        get {
            lock (mutex) {
                return (current, closed);
            }
        }
    }

    /// <summary>Whether there is a plan, or one of before this start whose notes are still good.</summary>
    internal bool Any {
        get {
            lock (mutex) {
                return plans.Count > 0;
            }
        }
    }

    /// <summary>What a login reads while the server is down for the restart; null otherwise.</summary>
    public string? ClosedText {
        get {
            lock (mutex) {
                return closed ? current!.Reason : null;
            }
        }
    }

    /// <summary>What is wrong with a restart as asked for; null when nothing is.</summary>
    public static string? Problem(int minutes, int downMinutes, string reason) {
        if (minutes is < 1 or > MAX_MINUTES) {
            return $"The restart is 1 to {MAX_MINUTES} minutes away.";
        }
        if (downMinutes is < 1 or > MAX_DOWN_MINUTES) {
            return $"The server is down for 1 to {MAX_DOWN_MINUTES} minutes.";
        }
        if (string.IsNullOrWhiteSpace(reason)) {
            return "The restart needs a reason.";
        }
        if (reason.Length > MAX_REASON) {
            return $"The reason has at most {MAX_REASON} characters.";
        }
        return ServerData.Shows(reason) ? null : "The reason has characters that are not seen (a line break, a control character).";
    }

    /// <summary>Announces a restart, or moves the announced one: the same plan then, so the notes given out stay good.
    /// Once the server is down for one, the next is a new plan: those who wait for the first come back before it.
    /// Stored is false when the row could not be written (the restart goes on, its players then log in themselves).</summary>
    public (RestartPlan Plan, bool Stored) Set(TimeSpan until, TimeSpan down, string reason) {
        lock (mutex) {
            Keys keys;
            if (current != null && !closed) {
                keys = plans[Convert.ToHexString(current.Id)];
            } else {
                ECDsa noteKey = ReturnProof.NewKey();
                using ECDsa serverKey = ReturnProof.NewKey();
                keys = new Keys(RandomNumberGenerator.GetBytes(ReturnProof.PLAN_SIZE), noteKey, ReturnProof.PublicKey(noteKey), ReturnProof.PrivateKey(serverKey));
                plans[Convert.ToHexString(keys.Id)] = keys;
            }
            current = new RestartPlan(keys.Id, Now + until, down, reason);
            closed = false;
            keys.Expiry = current.Due + down + Late;
            bool stored = true;
            try {
                store.Store(keys.Row, keys.Expiry.UtcDateTime);
            } catch (Exception ex) {
                stored = false;
                logger.Error("The restart's row is not stored ({Error})", Kind(ex));
            }
            Arm();
            return (current, stored);
        }
    }

    /// <summary>Takes the announced restart back. Once the server is down for it this opens the login again, and the
    /// notes stay good: the players who wait come back with them. Gives the plan that ended, or none.</summary>
    public RestartPlan? Cancel() {
        lock (mutex) {
            RestartPlan? ended = current;
            if (ended == null) {
                return null;
            }
            if (!closed) {
                Drop(Convert.ToHexString(ended.Id));
            }
            current = null;
            closed = false;
            Arm();
            return ended;
        }
    }

    /// <summary>The note of an account for the announced restart, and the server's public key; null when there is no
    /// such plan, the server is down already, or the key is none. passwordHash reads what is stored with the account; it
    /// is called outside the lock.</summary>
    public (byte[] Note, byte[] ServerKey)? Note(ReadOnlySpan<byte> planId, long accountId, ReadOnlySpan<byte> clientKey, Func<long, string?> passwordHash) {
        using (ECDsa? key = ReturnProof.FromPublic(clientKey)) {
            if (key == null || accountId == 0) {
                return null;
            }
        }
        lock (mutex) {
            if (!Announced(planId)) {
                return null;
            }
        }
        string? password = passwordHash(accountId);
        lock (mutex) {
            if (!Announced(planId)) {
                return null;
            }
            Keys keys = plans[Convert.ToHexString(planId)];
            return (ReturnProof.Note(keys.NoteKey!, keys.Id, accountId, clientKey, password), keys.ServerPublic);
        }
    }

    // In the lock.
    private bool Announced(ReadOnlySpan<byte> planId) => current != null && !closed && planId.SequenceEqual(current.Id);

    /// <summary>The server's proof for a login connection.</summary>
    public ReturnProveResponse Prove(ReadOnlySpan<byte> planId, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce) {
        var unknown = new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Unknown };
        if (planId.Length != ReturnProof.PLAN_SIZE || clientNonce.Length != ReturnProof.NONCE_SIZE || serverNonce.Length != ReturnProof.NONCE_SIZE) {
            return unknown;
        }
        Keys? keys;
        lock (mutex) {
            if (!plans.TryGetValue(Convert.ToHexString(planId), out keys) || Now >= keys.Expiry) {
                return unknown;
            }
            if (!Taken(keys)) {
                return new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Wait };
            }
        }
        using ECDsa serverKey = ReturnProof.FromPrivate(keys.ServerPrivate);
        return new ReturnProveResponse {
            Code = ReturnProveResponse.Types.Code.Ok,
            Signature = Google.Protobuf.ByteString.CopyFrom(ReturnProof.SignServer(serverKey, planId, clientNonce, serverNonce)),
            ServerKey = Google.Protobuf.ByteString.CopyFrom(keys.ServerPublic),
        };
    }

    /// <summary>The account of a login with a note, when the note is of a plan whose notes are taken, the account still
    /// has the password it had then, the connection's proof was made with the note's key, and the note has logins left.
    /// The login is counted; GiveBack takes that back when it was refused for another reason (maintenance, a full
    /// server). What costs nothing is asked first; passwordHash and the signatures come after it and outside the lock,
    /// and only the count is taken in it.</summary>
    public bool TryUse(ReturnLogin login, Func<long, string?> passwordHash, out long accountId, out string use) {
        accountId = 0;
        use = string.Empty;
        ReadOnlySpan<byte> clientNonce = login.ClientNonce.Span, serverNonce = login.ServerNonce.Span;
        if (!ReturnProof.TryRead(login.Note.Span, out byte[] planId, out long account, out byte[] clientKey)
            || clientNonce.Length != ReturnProof.NONCE_SIZE || serverNonce.Length != ReturnProof.NONCE_SIZE || login.Purpose is not (1 or ENTRY)) {
            return false;
        }
        string id = Convert.ToHexString(planId), client = Convert.ToHexString(clientKey);
        bool entry = login.Purpose == ENTRY;
        Keys? keys;
        lock (mutex) {
            keys = Usable(id, client, account, entry);
        }
        if (keys == null
            || !ReturnProof.IsClient(clientKey, (byte) login.Purpose, planId, clientNonce, serverNonce, keys.ServerPublic, login.Signature.Span)
            || !ReturnProof.IsNote(keys.NotePublic, login.Note.Span, passwordHash(account))) {
            return false;
        }
        lock (mutex) {
            // Asked again: others were served in between, maybe with this very note.
            if (Usable(id, client, account, entry) != keys) {
                return false;
            }
            (int logins, int entries) = keys.Used.GetValueOrDefault(client);
            keys.Used[client] = (logins + 1, entries + (entry ? 1 : 0));
        }
        accountId = account;
        use = $"{id}.{client}.{login.Purpose}";
        return true;
    }

    // In the lock: the plan, when its notes are taken now and the note of this key has a login of the kind left.
    private Keys? Usable(string id, string client, long accountId, bool entry) {
        if (!plans.TryGetValue(id, out Keys? keys) || Now >= keys.Expiry || !Taken(keys) || keys.Ended.Contains(accountId)) {
            return null;
        }
        (int logins, int entries) = keys.Used.GetValueOrDefault(client);
        return logins >= MAX_LOGINS || (entry && entries >= MAX_ENTRIES) ? null : keys;
    }

    /// <summary>An account is in. With its password (note false) its notes of the restarts before end: whoever still
    /// holds one is not the player who just came. The first login of all ends the plan's row, so that no later start of
    /// the World takes a note again that this one counted or ended.</summary>
    public void LoggedIn(long accountId, bool note) {
        lock (mutex) {
            foreach (Keys keys in plans.Values.Where(Taken)) {
                if (!note) {
                    keys.Ended.Add(accountId);
                }
                keys.RowGone = keys.RowGone || Delete(keys.Row);
            }
        }
    }

    public void GiveBack(string use) {
        string[] parts = use.Split('.');
        lock (mutex) {
            if (parts.Length == 3 && plans.TryGetValue(parts[0], out Keys? keys) && keys.Used.TryGetValue(parts[1], out (int Logins, int Entries) used)) {
                keys.Used[parts[1]] = (used.Logins - 1, used.Entries - (parts[2] == $"{ENTRY}" ? 1 : 0));
            }
        }
    }

    // Not before its time, and not while the server is still down for it: until then it is the announced one.
    private bool Taken(Keys keys) => !ReferenceEquals(keys.Id, current?.Id);

    // What went wrong with the store, without the error's own text: a database may name the row in it, and the row holds
    // the key the server proves itself with.
    private static string Kind(Exception ex) {
        Exception cause = ex.GetBaseException();
        return cause is DbException { SqlState: { Length: > 0 } state } ? $"{cause.GetType().Name} {state}" : cause.GetType().Name;
    }

    private static Keys? Read(string row) {
        const int size = ReturnProof.PLAN_SIZE + ReturnProof.KEY_SIZE + ReturnProof.PRIVATE_SIZE;
        if (!row.StartsWith(KEY, StringComparison.Ordinal) || row.Length != KEY.Length + size * 2) {
            return null;
        }
        try {
            byte[] bytes = Convert.FromHexString(row.AsSpan(KEY.Length));
            return new Keys(bytes[..ReturnProof.PLAN_SIZE], null, bytes[ReturnProof.PLAN_SIZE..^ReturnProof.PRIVATE_SIZE], bytes[^ReturnProof.PRIVATE_SIZE..]);
        } catch (Exception ex) when (ex is FormatException or CryptographicException) {
            return null;
        }
    }

    // In the lock.
    private void Drop(string id) {
        if (!plans.Remove(id, out Keys? keys)) {
            return;
        }
        if (!keys.RowGone) {
            Delete(keys.Row);
        }
        keys.Dispose();
    }

    private bool Delete(string row) {
        try {
            store.Delete(row);
            return true;
        } catch (Exception ex) {
            logger.Error("The row of an ended restart is not deleted ({Error}); the next login or a later start does it", Kind(ex));
            return false;
        }
    }

    // In the lock: one timer, for whatever comes next, and none without a plan.
    private void Arm() {
        DateTimeOffset? next = current != null && !closed ? current.Due : null;
        foreach (Keys keys in plans.Values) {
            next = next == null || keys.Expiry < next ? keys.Expiry : next;
        }
        if (next == null || disposed) {
            timer?.Dispose();
            timer = null;
            return;
        }
        TimeSpan wait = next.Value - Now;
        wait = wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
        timer ??= clock.CreateTimer(_ => Tick(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        timer.Change(wait, Timeout.InfiniteTimeSpan);
    }

    private void Tick() {
        RestartPlan? due = null;
        bool over = false;
        lock (mutex) {
            if (disposed) {
                return;
            }
            if (current != null && !closed && Now >= current.Due) {
                closed = true;
                due = current;
            }
            foreach (string id in plans.Where(plan => Now >= plan.Value.Expiry).Select(plan => plan.Key).ToArray()) {
                // A server that never went down for its restart, or was opened by nobody: the login opens again.
                if (current != null && id == Convert.ToHexString(current.Id)) {
                    current = null;
                    closed = false;
                    over = true;
                }
                Drop(id);
            }
            Arm();
        }
        if (due != null) {
            try {
                Due?.Invoke(due);
            } catch (Exception ex) {
                logger.Error(ex, "The restart at its time");
            }
        }
        if (over) {
            try {
                Over?.Invoke();
            } catch (Exception ex) {
                logger.Error(ex, "The restart that ended by itself");
            }
        }
    }

    public void Dispose() {
        lock (mutex) {
            disposed = true;
            timer?.Dispose();
            timer = null;
            foreach (Keys keys in plans.Values) {
                keys.Dispose();
            }
            plans.Clear();
            current = null;
            closed = false;
        }
    }
}
