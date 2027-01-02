using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using Maple2.Server.Core.Network;
using Maple2.Server.Global.Service;
using Maple2.Server.World.Restart;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.World;

/// <summary>A clock the test moves; its timers run inside Advance, in the order of their times.</summary>
internal sealed class HandClock : TimeProvider {
    private sealed class HandTimer(HandClock clock, TimerCallback callback, object? state) : ITimer {
        public DateTimeOffset? At;

        public bool Change(TimeSpan dueTime, TimeSpan period) {
            At = dueTime == Timeout.InfiniteTimeSpan ? null : clock.now + dueTime;
            return true;
        }

        public void Run() {
            At = null;
            callback(state);
        }

        public void Dispose() => clock.timers.Remove(this);
        public ValueTask DisposeAsync() {
            Dispose();
            return default;
        }
    }

    private readonly List<HandTimer> timers = [];
    private DateTimeOffset now = new(2030, 1, 2, 3, 4, 5, TimeSpan.Zero);

    public int Made { get; private set; }
    public int Running => timers.Count(timer => timer.At != null);

    public override DateTimeOffset GetUtcNow() => now;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) {
        var timer = new HandTimer(this, callback, state);
        timer.Change(dueTime, period);
        timers.Add(timer);
        Made++;
        return timer;
    }

    public void Advance(TimeSpan time) {
        DateTimeOffset end = now + time;
        while (timers.Where(timer => timer.At <= end).MinBy(timer => timer.At) is { } next) {
            now = next.At!.Value > now ? next.At.Value : now;
            next.Run();
        }
        now = end;
    }
}

internal sealed class HandStore : IRestartStore {
    public readonly Dictionary<string, DateTime> Rows = new();
    public int Calls;
    public bool Fails;

    public IEnumerable<(string Key, DateTime Expiry)> Load() => Rows.Select(row => (row.Key, row.Value));

    public void Store(string key, DateTime expiry) {
        Calls++;
        if (Fails) {
            throw new InvalidOperationException($"no database for {key}");
        }
        Rows[key] = expiry;
    }

    public void Delete(string key) {
        Calls++;
        if (Fails) {
            throw new InvalidOperationException($"no database for {key}");
        }
        Rows.Remove(key);
    }
}

/// <summary>A client's half of the return: its key, its note, and a login connection's numbers and proof.</summary>
internal sealed class Returner : IDisposable {
    public readonly ECDsa Key = ReturnProof.NewKey();
    public byte[] Note = [];
    public byte[] ServerKey = [];
    public byte[] PublicKey => ReturnProof.PublicKey(Key);

    public Returner Take(RestartPlans plans, byte[] planId, long account, string? password = "hash") {
        (Note, ServerKey) = plans.Note(planId, account, PublicKey, _ => password)!.Value;
        return this;
    }

    public ReturnLogin Login(byte[] planId, int purpose) {
        byte[] client = RandomNumberGenerator.GetBytes(32), server = RandomNumberGenerator.GetBytes(32);
        return new ReturnLogin {
            Note = ByteString.CopyFrom(Note),
            Purpose = purpose,
            ClientNonce = ByteString.CopyFrom(client),
            ServerNonce = ByteString.CopyFrom(server),
            Signature = ByteString.CopyFrom(ReturnProof.SignClient(Key, (byte) purpose, planId, client, server, ServerKey)),
        };
    }

    public void Dispose() => Key.Dispose();
}

// The planned restart the World keeps (RestartPlans): announced, moved, taken back, its time, and the notes before and
// after the restart, on a clock and a store of the test.
public class RestartPlansTests {
    private const long Account = 77;
    private static readonly TimeSpan Ten = TimeSpan.FromMinutes(10);

    private HandClock clock = null!;
    private HandStore store = null!;
    private RestartPlans plans = null!;
    private List<RestartPlan> due = null!;
    private Returner client = null!;

    [SetUp]
    public void SetUp() {
        clock = new HandClock();
        store = new HandStore();
        client = new Returner();
        plans = World();
    }

    [TearDown]
    public void TearDown() {
        plans.Dispose();
        client.Dispose();
    }

    // The World starts (again).
    private RestartPlans World() {
        due = [];
        var made = new RestartPlans(store, clock);
        made.Due += due.Add;
        return made;
    }

    private void Restart() {
        plans.Dispose();
        plans = World();
    }

    private ReturnProveResponse.Types.Code Prove(byte[] plan) => plans.Prove(plan, new byte[32], new byte[32]).Code;
    private static string? Hash(long accountId) => "hash";
    private bool Use(ReturnLogin login) => plans.TryUse(login, Hash, out _, out _);

    // An owner who never uses the command: no row, no timer, no key, nothing to tell a channel.
    [Test]
    public void WithoutARestart_NothingIsStoredOrTimed() {
        clock.Advance(TimeSpan.FromDays(3));
        plans.Cancel();

        Assert.Multiple(() => {
            Assert.That(store.Calls, Is.Zero);
            Assert.That(store.Rows, Is.Empty);
            Assert.That(clock.Made, Is.Zero);
            Assert.That(plans.Any, Is.False);
            Assert.That(plans.Current.Plan, Is.Null);
            Assert.That(plans.ClosedText, Is.Null);
            Assert.That(Prove(new byte[16]), Is.EqualTo(ReturnProveResponse.Types.Code.Unknown));
        });
    }

    [TestCase(0, 10, "x", false)]
    [TestCase(1, 10, "x", true)]
    [TestCase(1440, 720, "x", true)]
    [TestCase(1441, 10, "x", false)]
    [TestCase(-5, 10, "x", false)]
    [TestCase(5, 0, "x", false)]
    [TestCase(5, 721, "x", false)]
    [TestCase(5, 10, " ", false)]
    [TestCase(5, 10, "", false)]
    public void WhatMayBeAsked(int minutes, int down, string reason, bool taken) {
        Assert.That(RestartPlans.Problem(minutes, down, reason), taken ? Is.Null : Is.Not.Null);
    }

    [Test]
    public void AReason_HasAtMost200Characters() {
        Assert.That(RestartPlans.Problem(5, 10, new string('a', 200)), Is.Null);
        Assert.That(RestartPlans.Problem(5, 10, new string('a', 201)), Is.Not.Null);
    }

    [Test]
    public void AtItsTime_TheLoginCloses_AndItIsToldOnce() {
        (RestartPlan plan, bool stored) = plans.Set(Ten, Ten, "Update");
        clock.Advance(Ten - TimeSpan.FromSeconds(1));
        Assert.That(plans.ClosedText, Is.Null);
        Assert.That(due, Is.Empty);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(() => {
            Assert.That(stored, Is.True);
            Assert.That(due.Single().Id, Is.EqualTo(plan.Id));
            Assert.That(plans.ClosedText, Is.EqualTo("Update"));
            Assert.That(plans.Current.Closed, Is.True);
        });
        clock.Advance(Ten);
        Assert.That(due, Has.Count.EqualTo(1));
    }

    // The whole way: the note before, the World's new start, the proof, both logins.
    [Test]
    public void ANote_LogsItsAccountInAfterTheWorldStartedAgain() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        Restart();

        byte[] mine = RandomNumberGenerator.GetBytes(32), theirs = RandomNumberGenerator.GetBytes(32);
        ReturnProveResponse proof = plans.Prove(plan, mine, theirs);
        bool list = plans.TryUse(client.Login(plan, 1), Hash, out long first, out _);
        bool characters = plans.TryUse(client.Login(plan, 2), Hash, out long second, out _);

        Assert.Multiple(() => {
            Assert.That(proof.Code, Is.EqualTo(ReturnProveResponse.Types.Code.Ok));
            Assert.That(ReturnProof.IsServer(client.ServerKey, plan, mine, theirs, proof.Signature.Span), Is.True);
            Assert.That(proof.ServerKey.ToByteArray(), Is.EqualTo(client.ServerKey));
            Assert.That((list, first), Is.EqualTo((true, Account)));
            Assert.That((characters, second), Is.EqualTo((true, Account)));
            Assert.That(plans.ClosedText, Is.Null, "the server is open after its start");
            Assert.That(plans.Current.Plan, Is.Null);
            Assert.That(plans.Any, Is.True);
        });
    }

    // Before the time a note is worth nothing, and while the server is down for it neither.
    [Test]
    public void ANote_IsNotTakenBeforeTheRestart() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);

        Assert.That(Use(client.Login(plan, 2)), Is.False, "before");
        Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Wait));
        clock.Advance(Ten);
        Assert.That(Use(client.Login(plan, 2)), Is.False, "down");
        Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Wait));
    }

    [Test]
    public void NoNotes_OnceTheServerIsDown_ForAnotherPlan_OrWithoutAKeyOrAccount() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        Assert.Multiple(() => {
            Assert.That(plans.Note(new byte[16], Account, client.PublicKey, Hash), Is.Null);
            Assert.That(plans.Note(plan, 0, client.PublicKey, Hash), Is.Null);
            Assert.That(plans.Note(plan, Account, new byte[64], Hash), Is.Null);
            Assert.That(plans.Note(plan, Account, client.PublicKey, Hash), Is.Not.Null);
        });
        clock.Advance(Ten);
        Assert.That(plans.Note(plan, Account, client.PublicKey, Hash), Is.Null);
        Restart();
        Assert.That(plans.Note(plan, Account, client.PublicKey, Hash), Is.Null, "the half that makes notes is not stored");
    }

    // The row holds no key that makes a note: with all of it, a note of one's own is refused.
    [Test]
    public void TheStoredRow_MakesNoNote() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        byte[] row = Convert.FromHexString(store.Rows.Keys.Single()["Return-".Length..]);
        clock.Advance(Ten);
        Restart();

        using ECDsa stolen = ReturnProof.FromPrivate(row.AsSpan(row.Length - 32));
        client.Note = ReturnProof.Note(stolen, plan, Account, client.PublicKey, "hash");
        client.ServerKey = ReturnProof.PublicKey(stolen);

        Assert.That(row, Has.Length.EqualTo(112));
        Assert.That(Use(client.Login(plan, 2)), Is.False);
    }

    [Test]
    public void ACopiedNote_IsWorthNothingWithoutItsKey() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        Restart();

        using var thief = new Returner { Note = client.Note, ServerKey = client.ServerKey };
        ReturnLogin seen = client.Login(plan, 2);
        ReturnLogin again = seen.Clone();
        again.ServerNonce = ByteString.CopyFrom(RandomNumberGenerator.GetBytes(32));
        ReturnLogin promoted = client.Login(plan, 1);
        promoted.Purpose = 2;

        Assert.Multiple(() => {
            Assert.That(Use(thief.Login(plan, 2)), Is.False, "with a key of his own");
            Assert.That(Use(again), Is.False, "a login he saw, on a connection of his own");
            Assert.That(Use(promoted), Is.False, "the list's login for the characters");
            Assert.That(Use(seen), Is.True);
        });
    }

    [Test]
    public void ALoginWithAPartOfAnotherSize_IsRefused() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        Restart();

        void Refused(Action<ReturnLogin> change) {
            ReturnLogin login = client.Login(plan, 2);
            change(login);
            Assert.That(Use(login), Is.False);
        }

        Refused(login => login.Note = ByteString.Empty);
        Refused(login => login.Note = ByteString.CopyFrom(client.Note.AsSpan(1)));
        Refused(login => login.ClientNonce = ByteString.Empty);
        Refused(login => login.ServerNonce = ByteString.CopyFrom(new byte[31]));
        Refused(login => login.Signature = ByteString.Empty);
        Refused(login => login.Purpose = 0);
        Refused(login => login.Purpose = 3);
        Refused(login => login.Purpose = 258);
        Assert.That(Use(client.Login(plan, 2)), Is.True);
    }

    // Three entries, twenty logins; what was refused for another reason is given back.
    [Test]
    public void ANote_HasAnEnd() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        using Returner second = new Returner().Take(plans, plan, Account + 1);
        clock.Advance(Ten);
        Restart();

        for (int i = 0; i < 2; i++) {
            Assert.That(Use(client.Login(plan, 2)), Is.True);
        }
        for (int i = 0; i < 50; i++) {
            Assert.That(plans.TryUse(client.Login(plan, 2), Hash, out _, out string use), Is.True, "a full server asked again");
            plans.GiveBack(use);
        }
        Assert.That(Use(client.Login(plan, 2)), Is.True);
        Assert.That(Use(client.Login(plan, 2)), Is.False, "a fourth entry");
        for (int i = 3; i < RestartPlans.MAX_LOGINS; i++) {
            Assert.That(Use(client.Login(plan, 1)), Is.True);
        }
        Assert.That(Use(client.Login(plan, 1)), Is.False, "a twenty-first login");
        Assert.That(Use(second.Login(plan, 2)), Is.True, "another player's note");
    }

    // The note stands for the password the account had when it was made.
    [Test]
    public void AChangedPassword_EndsTheNote() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        Restart();

        Assert.That(plans.TryUse(client.Login(plan, 2), _ => "changed", out _, out _), Is.False);
        Assert.That(plans.TryUse(client.Login(plan, 2), _ => null, out _, out _), Is.False);
        Assert.That(Use(client.Login(plan, 2)), Is.True);
    }

    // What costs nothing is asked first: the database is not read for a note that is refused anyway.
    [Test]
    public void APasswordIsRead_OnlyForALoginThatMayBeGood() {
        int reads = 0;
        string? Read(long accountId) {
            reads++;
            return "hash";
        }
        bool Try(ReturnLogin login) => plans.TryUse(login, Read, out _, out _);

        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        Assert.That(Try(client.Login(plan, 2)), Is.False, "before the restart");
        clock.Advance(Ten);
        Restart();
        ReturnLogin other = client.Login(plan, 2), unsigned = client.Login(plan, 2);
        byte[] changed = client.Note.ToArray();
        changed[5] ^= 1;
        other.Note = ByteString.CopyFrom(changed);
        unsigned.Signature = ByteString.CopyFrom(new byte[64]);
        Assert.That(Try(other), Is.False, "another plan");
        Assert.That(Try(unsigned), Is.False, "not the note's own client");
        for (int i = 0; i < RestartPlans.MAX_ENTRIES; i++) {
            Assert.That(Use(client.Login(plan, 2)), Is.True);
        }
        Assert.That(Try(client.Login(plan, 2)), Is.False, "used up");
        Assert.That(reads, Is.Zero);
    }

    // While a login reads its password the others go on, also one with the same note: together they get no more entries.
    [Test]
    public void LoginsAtTheSameMoment_DoNotWaitForEachOther_AndShareTheEntries() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        Restart();

        int inside = 0;
        string? Read(long accountId) {
            // On another thread: a lock held here would keep it out.
            Assert.That(Task.Run(() => plans.Any).Wait(TimeSpan.FromSeconds(30)), Is.True);
            if (++inside <= RestartPlans.MAX_ENTRIES) {
                Assert.That(Use(client.Login(plan, 2)), Is.True);
            }
            return "hash";
        }

        Assert.That(plans.TryUse(client.Login(plan, 2), Read, out _, out _), Is.True, "two of three");
        Assert.That(plans.TryUse(client.Login(plan, 2), Read, out _, out _), Is.False, "the last one went to the other");
        Assert.That(inside, Is.EqualTo(2));
    }

    // The player who logged in with the password is there; who still holds a note of that account is somebody else.
    [Test]
    public void ALoginWithThePassword_EndsTheAccountsNotes_AndNoOthers() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        using Returner other = new Returner().Take(plans, plan, Account + 1);
        clock.Advance(Ten);
        Restart();

        Assert.That(Use(client.Login(plan, 1)), Is.True);
        plans.LoggedIn(Account, note: true);
        Assert.That(Use(client.Login(plan, 2)), Is.True, "its own login with the note ends nothing");
        plans.LoggedIn(Account, note: false);

        Assert.That(Use(client.Login(plan, 2)), Is.False);
        Assert.That(Use(client.Login(plan, 1)), Is.False);
        Assert.That(Use(other.Login(plan, 2)), Is.True);
    }

    // Also when it comes between a note's look and its count.
    [Test]
    public void ALoginWithThePassword_AtTheSameMoment_EndsTheNote() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        Restart();

        bool used = plans.TryUse(client.Login(plan, 2), _ => {
            plans.LoggedIn(Account, note: false);
            return "hash";
        }, out _, out _);

        Assert.That(used, Is.False);
    }

    // The staff that log in while the plan is announced, or the server down for it, end no note and no row.
    [Test]
    public void ALoginBeforeTheRestart_EndsNothing() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        plans.LoggedIn(Account, note: false);
        clock.Advance(Ten);
        plans.LoggedIn(Account, note: false);
        Assert.That(store.Rows, Has.Count.EqualTo(1));
        Restart();
        Assert.That(Use(client.Login(plan, 2)), Is.True);
    }

    // What this start counted another could not know: the row goes with the first login, the notes go on in memory.
    [Test]
    public void TheFirstLogin_EndsTheRow_AndNoLaterStartTakesTheNotes() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        using Returner other = new Returner().Take(plans, plan, Account + 1);
        clock.Advance(Ten);
        Restart();
        Restart();
        Assert.That(store.Rows, Has.Count.EqualTo(1), "nobody came yet");

        Assert.That(Use(client.Login(plan, 2)), Is.True);
        plans.LoggedIn(Account, note: true);
        Assert.That(store.Rows, Is.Empty);
        int calls = store.Calls;
        plans.LoggedIn(Account + 2, note: false);
        Assert.That(store.Calls, Is.EqualTo(calls), "once");
        Assert.That(Use(other.Login(plan, 2)), Is.True);

        Restart();
        Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Unknown));
        Assert.That(Use(client.Login(plan, 2)), Is.False);
    }

    [Test]
    public void ARowThatIsNotDeleted_IsTriedAgainAtTheNextLogin() {
        plans.Set(Ten, Ten, "Update");
        clock.Advance(Ten);
        Restart();
        store.Fails = true;
        plans.LoggedIn(Account, note: true);
        store.Fails = false;
        Assert.That(store.Rows, Has.Count.EqualTo(1));
        plans.LoggedIn(Account, note: true);
        Assert.That(store.Rows, Is.Empty);
    }

    [Test]
    public void AMovedRestart_KeepsItsNotes() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(TimeSpan.FromMinutes(5));

        RestartPlan moved = plans.Set(TimeSpan.FromMinutes(30), Ten, "Later").Plan;
        clock.Advance(TimeSpan.FromMinutes(29));

        Assert.That(moved.Id, Is.EqualTo(plan));
        Assert.That(due, Is.Empty, "the first time passed");
        Assert.That(store.Rows, Has.Count.EqualTo(1));
        Assert.That(store.Rows.Values.Single(), Is.EqualTo((moved.Due + Ten + RestartPlans.Late).UtcDateTime));
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.That(due.Single().Reason, Is.EqualTo("Later"));
        Restart();
        Assert.That(Use(client.Login(plan, 2)), Is.True);
    }

    [Test]
    public void ACancelledRestart_LeavesNothing_AndItsNotesEnd() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);

        RestartPlan? ended = plans.Cancel();

        clock.Advance(TimeSpan.FromHours(3));
        Assert.Multiple(() => {
            Assert.That(ended!.Id, Is.EqualTo(plan));
            Assert.That(plans.Cancel(), Is.Null);
            Assert.That(store.Rows, Is.Empty);
            Assert.That(clock.Running, Is.Zero);
            Assert.That(due, Is.Empty);
            Assert.That(plans.ClosedText, Is.Null);
            Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Unknown));
            Assert.That(Use(client.Login(plan, 2)), Is.False);
        });
    }

    // The owner started only the channels again: the command opens the login, and those who wait come back.
    [Test]
    public void TakenBackWhileDown_TheLoginOpens_AndTheNotesAreTaken() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);

        plans.Cancel();

        Assert.Multiple(() => {
            Assert.That(plans.ClosedText, Is.Null);
            Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Ok));
            Assert.That(Use(client.Login(plan, 2)), Is.True);
        });
    }

    // A second restart while the players of the first still wait: theirs are taken at once, the new one is its own plan.
    [Test]
    public void AnotherRestartWhileDown_IsANewPlan() {
        byte[] first = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, first, Account);
        clock.Advance(Ten);

        byte[] second = plans.Set(Ten, Ten, "Again").Plan.Id;

        Assert.Multiple(() => {
            Assert.That(second, Is.Not.EqualTo(first));
            Assert.That(plans.ClosedText, Is.Null);
            Assert.That(Use(client.Login(first, 2)), Is.True);
            Assert.That(Prove(second), Is.EqualTo(ReturnProveResponse.Types.Code.Wait));
            Assert.That(store.Rows, Has.Count.EqualTo(2));
        });
    }

    [Test]
    public void AnHourPastTheExpectedTime_TheNotesEnd_AndTheRowGoes() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten + Ten);
        Restart();
        clock.Advance(RestartPlans.Late - TimeSpan.FromSeconds(1));
        Assert.That(Use(client.Login(plan, 2)), Is.True);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(() => {
            Assert.That(Use(client.Login(plan, 2)), Is.False);
            Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Unknown));
            Assert.That(store.Rows, Is.Empty);
            Assert.That(clock.Running, Is.Zero);
            Assert.That(plans.Any, Is.False);
        });
    }

    // The longest plan there is, and a World that stops (a crash, an early restart) and is up again at once: its notes
    // are good for an hour from there, not until the plan's own end a day and a half later.
    [Test]
    public void AWorldThatIsUpEarly_TakesTheNotesForAnHour() {
        byte[] plan = plans.Set(TimeSpan.FromMinutes(RestartPlans.MAX_MINUTES), TimeSpan.FromMinutes(RestartPlans.MAX_DOWN_MINUTES), "Update").Plan.Id;
        client.Take(plans, plan, Account);
        Restart();
        clock.Advance(RestartPlans.Late - TimeSpan.FromSeconds(1));
        Assert.That(Use(client.Login(plan, 2)), Is.True);

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(() => {
            Assert.That(Use(client.Login(plan, 2)), Is.False);
            Assert.That(Prove(plan), Is.EqualTo(ReturnProveResponse.Types.Code.Unknown));
            Assert.That(store.Rows, Is.Empty);
            Assert.That(plans.Any, Is.False);
        });
    }

    // Nobody stopped the World: after that hour its login opens by itself.
    [Test]
    public void AWorldThatNeverWentDown_OpensAgain() {
        plans.Set(Ten, Ten, "Update");
        clock.Advance(Ten);
        Assert.That(plans.ClosedText, Is.Not.Null);
        clock.Advance(Ten + RestartPlans.Late);

        Assert.That(plans.ClosedText, Is.Null);
        Assert.That(plans.Current.Plan, Is.Null);
        Assert.That(store.Rows, Is.Empty);
    }

    [Test]
    public void OldAndDamagedRows_AreDeletedAtTheStart() {
        plans.Set(Ten, Ten, "Update");
        string good = store.Rows.Keys.Single();
        store.Rows[good] = clock.GetUtcNow().UtcDateTime.AddSeconds(-1);
        store.Rows["Return-" + new string('Z', good.Length - 7)] = DateTime.MaxValue;
        store.Rows["Return-00"] = DateTime.MaxValue;
        store.Rows["Return-" + new string('0', good.Length - 7)] = DateTime.MaxValue;

        Restart();

        Assert.That(store.Rows, Is.Empty);
        Assert.That(plans.Any, Is.False);
    }

    // An old row that cannot be deleted does not cost the players of this restart their notes.
    [Test]
    public void AnOldRowThatStays_LeavesTheOthers() {
        byte[] plan = plans.Set(Ten, Ten, "Update").Plan.Id;
        client.Take(plans, plan, Account);
        clock.Advance(Ten);
        (string good, DateTime end) = store.Rows.Single();
        store.Rows.Clear();
        store.Rows["Return-00"] = DateTime.MaxValue;
        store.Rows[good] = end;
        store.Fails = true;

        Restart();

        Assert.That(Use(client.Login(plan, 2)), Is.True);
    }

    [Test]
    public void AStoreThatFails_LeavesTheRestart() {
        store.Fails = true;
        (RestartPlan plan, bool stored) = plans.Set(Ten, Ten, "Update");
        clock.Advance(Ten);

        Assert.That(stored, Is.False);
        Assert.That(due.Single().Id, Is.EqualTo(plan.Id));
    }

    private sealed class Lines(List<string> lines) : ILogEventSink {
        public void Emit(LogEvent logEvent) => lines.Add($"{logEvent.RenderMessage()} {logEvent.Exception}");
    }

    // The row holds the key the server proves itself with, and a database may name the row in its error.
    [Test]
    [NonParallelizable] // Log.Logger is process wide
    public void AStoreThatFails_LeavesNoRowInTheLog() {
        List<string> lines = [];
        ILogger before = Log.Logger;
        Log.Logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(new Lines(lines)).CreateLogger();
        try {
            Restart();
            plans.Set(Ten, Ten, "Update");
            string row = store.Rows.Keys.Single();
            store.Fails = true;
            plans.Set(Ten, Ten, "Moved");
            plans.Cancel();
            store.Rows[row] = DateTime.MinValue;
            Restart();
        } finally {
            Log.Logger = before;
        }

        Assert.That(lines, Has.Count.EqualTo(3).And.All.Contain(nameof(InvalidOperationException)));
        Assert.That(lines, Has.None.Contain("Return-"));
    }
}
