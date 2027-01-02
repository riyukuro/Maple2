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
/// for as long as its notes are good: its id, the public key its notes are checked with, the key the server proves
/// itself with, and when it ends. Without a restart command nothing is stored, made or timed.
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

    private sealed class Keys(byte[] id, ECDsa? noteKey, byte[] notePublic, ECDsa serverKey) : IDisposable {
        public readonly byte[] Id = id;
        // The half that makes notes: never stored, so a plan of before this start gives none.
        public readonly ECDsa? NoteKey = noteKey;
        public readonly byte[] NotePublic = notePublic;
        public readonly ECDsa ServerKey = serverKey;
        public readonly byte[] ServerPublic = ReturnProof.PublicKey(serverKey);
        public DateTimeOffset Expiry;
        public readonly Dictionary<string, (int Logins, int Entries)> Used = new();

        public string Row => KEY + Convert.ToHexString([.. Id, .. NotePublic, .. ReturnProof.PrivateKey(ServerKey)]);

        public void Dispose() {
            NoteKey?.Dispose();
            ServerKey.Dispose();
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

    public RestartPlans(IRestartStore store, TimeProvider? clock = null) {
        this.store = store;
        this.clock = clock ?? TimeProvider.System;
        try {
            foreach ((string row, DateTime expiry) in store.Load().ToArray()) {
                Keys? plan = Read(row);
                if (plan == null || expiry <= Now.UtcDateTime) {
                    plan?.Dispose();
                    store.Delete(row);
                    continue;
                }
                var end = new DateTimeOffset(DateTime.SpecifyKind(expiry, DateTimeKind.Utc));
                plan.Expiry = end < Now + Late ? end : Now + Late;
                plans[Convert.ToHexString(plan.Id)] = plan;
            }
        } catch (Exception ex) {
            logger.Error("The notes of the last restart cannot be read ({Error}): its players log in themselves", Kind(ex));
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
    public bool Any {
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
                keys = new Keys(RandomNumberGenerator.GetBytes(ReturnProof.PLAN_SIZE), noteKey, ReturnProof.PublicKey(noteKey), ReturnProof.NewKey());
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
    /// such plan, the server is down already, or the key is none.</summary>
    public (byte[] Note, byte[] ServerKey)? Note(ReadOnlySpan<byte> planId, long accountId, ReadOnlySpan<byte> clientKey) {
        using (ECDsa? key = ReturnProof.FromPublic(clientKey)) {
            if (key == null || accountId == 0) {
                return null;
            }
        }
        lock (mutex) {
            if (current == null || closed || !planId.SequenceEqual(current.Id)) {
                return null;
            }
            Keys keys = plans[Convert.ToHexString(current.Id)];
            return (ReturnProof.Note(keys.NoteKey!, keys.Id, accountId, clientKey), keys.ServerPublic);
        }
    }

    /// <summary>The server's proof for a login connection.</summary>
    public ReturnProveResponse Prove(ReadOnlySpan<byte> planId, ReadOnlySpan<byte> clientNonce, ReadOnlySpan<byte> serverNonce) {
        var unknown = new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Unknown };
        if (planId.Length != ReturnProof.PLAN_SIZE || clientNonce.Length != ReturnProof.NONCE_SIZE || serverNonce.Length != ReturnProof.NONCE_SIZE) {
            return unknown;
        }
        lock (mutex) {
            if (!plans.TryGetValue(Convert.ToHexString(planId), out Keys? keys) || Now >= keys.Expiry) {
                return unknown;
            }
            if (!Taken(keys)) {
                return new ReturnProveResponse { Code = ReturnProveResponse.Types.Code.Wait };
            }
            return new ReturnProveResponse {
                Code = ReturnProveResponse.Types.Code.Ok,
                Signature = Google.Protobuf.ByteString.CopyFrom(ReturnProof.SignServer(keys.ServerKey, planId, clientNonce, serverNonce)),
                ServerKey = Google.Protobuf.ByteString.CopyFrom(keys.ServerPublic),
            };
        }
    }

    /// <summary>The account of a login with a note, when the note is of a plan whose notes are taken, the connection's
    /// proof was made with the note's key, and the note has logins left. The login is counted; GiveBack takes that
    /// back when it was refused for another reason (maintenance, a full server).</summary>
    public bool TryUse(ReturnLogin login, out long accountId, out string use) {
        accountId = 0;
        use = string.Empty;
        ReadOnlySpan<byte> note = login.Note.Span;
        ReadOnlySpan<byte> clientNonce = login.ClientNonce.Span, serverNonce = login.ServerNonce.Span;
        if (note.Length != ReturnProof.NOTE_SIZE || clientNonce.Length != ReturnProof.NONCE_SIZE || serverNonce.Length != ReturnProof.NONCE_SIZE
            || login.Purpose is not (1 or ENTRY)) {
            return false;
        }
        ReadOnlySpan<byte> planId = note.Slice(1, ReturnProof.PLAN_SIZE);
        string id = Convert.ToHexString(planId);
        lock (mutex) {
            if (!plans.TryGetValue(id, out Keys? keys) || Now >= keys.Expiry || !Taken(keys)) {
                return false;
            }
            using ECDsa? noteKey = ReturnProof.FromPublic(keys.NotePublic);
            if (noteKey == null || !ReturnProof.TryRead(noteKey, planId, note, out long account, out byte[] clientKey)
                || !ReturnProof.IsClient(clientKey, (byte) login.Purpose, planId, clientNonce, serverNonce, keys.ServerPublic, login.Signature.Span)) {
                return false;
            }
            string client = Convert.ToHexString(clientKey);
            (int logins, int entries) = keys.Used.GetValueOrDefault(client);
            if (logins >= MAX_LOGINS || (login.Purpose == ENTRY && entries >= MAX_ENTRIES)) {
                return false;
            }
            keys.Used[client] = (logins + 1, entries + (login.Purpose == ENTRY ? 1 : 0));
            accountId = account;
            use = $"{id}.{client}.{login.Purpose}";
            return true;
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
            return new Keys(bytes[..ReturnProof.PLAN_SIZE], null, bytes[ReturnProof.PLAN_SIZE..^ReturnProof.PRIVATE_SIZE], ReturnProof.FromPrivate(bytes.AsSpan(size - ReturnProof.PRIVATE_SIZE)));
        } catch (Exception ex) when (ex is FormatException or CryptographicException) {
            return null;
        }
    }

    // In the lock.
    private void Drop(string id) {
        if (!plans.Remove(id, out Keys? keys)) {
            return;
        }
        try {
            store.Delete(keys.Row);
        } catch (Exception ex) {
            logger.Error("The row of an ended restart is not deleted ({Error}); the first start after its end does it", Kind(ex));
        }
        keys.Dispose();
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
