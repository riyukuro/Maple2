using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Tests.Game;
using Maple2.Tools.Scheduler;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A session's timed save and the save after a field entry are written beside the field's thread: it copies the state
// and goes on, another thread writes the copy, and the field's thread ends the save. The test's thread is the field's
// thread here. With MS2_TEST_GAME_DB (the connection string of a scratch MySQL game database) they run on it, else on
// the in-memory store.
public class BackgroundSaveTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(8);
    // A wait that must not end.
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

    private sealed class Recorder : FieldPacketHandler {
        public override RecvOp OpCode => RecvOp.RequestQuit;
        public readonly List<GameSession> Handled = [];
        public Action<GameSession> Run = _ => { };
        public override void Handle(GameSession session, IByteReader packet) {
            Handled.Add(session);
            Run(session);
        }
    }

    private TestGameSession test = null!;
    private GameSession session = null!;
    private FieldManager field = null!;
    // The write waits for this.
    private ManualResetEventSlim mayWrite = null!;
    private int writesBegun;

    [SetUp]
    public void SetUp() {
        DbContextOptions? options = Connection == null ? null
            : new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
        test = new TestGameSession(options);
        session = Playing(test);
        field = session.Field!;
        // The field's packet queue: the test's field has no loop, and none of its own.
        FieldInfo queued = typeof(FieldManager).GetField("queuedPackets", Any)!;
        queued.SetValue(field, Activator.CreateInstance(queued.FieldType));
        session.SavesBehind = true;
        session.LockBackoffMs = 0;
        mayWrite = new ManualResetEventSlim();
        writesBegun = 0;
        session.BeforeWrite = () => {
            Interlocked.Increment(ref writesBegun);
            mayWrite.Wait(Long);
        };
        WorldCallDeadline.FieldThread = true;
    }

    [TearDown]
    public void TearDown() {
        WorldCallDeadline.FieldThread = false;
        mayWrite.Set();
        test.FailSave = null;
        typeof(GameSession).GetMethod("SettleSaves", Any)!.Invoke(session, null);
        session.Dispose();
        mayWrite.Dispose();
    }

    // A session that plays, so its saves and its Dispose run whole.
    private static GameSession Playing(TestGameSession test) {
        GameSession session = test.Start();
        test.SavingConfig(session);
        var server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        session.GroupChats = new ConcurrentDictionary<int, GroupChatManager>();
        session.Clubs = new ConcurrentDictionary<long, ClubManager>();
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging), Any)!.SetValue(session, new long[18]);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging), Any)!.SetValue(session, new (long Uid, int Amount)[100]);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler), Any)!.SetValue(session, new EventQueue(Serilog.Log.Logger));
        // No party: its disband at logout sends nothing.
        session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
        typeof(GameSession).GetField("gameDisposeState", Any)!.SetValue(session, 0);
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        session.State = SessionState.Connected;
        // What the field's RemovePlayer reads of the half-built test field.
        session.Ride = new RideManager(session);
        FieldManager field = session.Field!;
        typeof(FieldManager).GetField("fieldReactors", Any)!.SetValue(field, new ConcurrentDictionary<int, FieldReactor>());
        typeof(FieldManager).GetField("<Rps>k__BackingField", Any)!.SetValue(field, new Maple2.Model.Validators.RpsMatchTable());
        typeof(FieldManager).GetField("<CoupleDance>k__BackingField", Any)!.SetValue(field, new Maple2.Model.Validators.CoupleDanceMatchTable());
        return session;
    }

    private void WriteBegins(int count = 1) =>
        Assert.That(SpinWait.SpinUntil(() => Volatile.Read(ref writesBegun) >= count, Long), Is.True, "no write began");

    // The field's thread runs what is due until the save has ended.
    private void SaveEnds() {
        Assert.That(SpinWait.SpinUntil(() => {
            field.RunFieldActions();
            return !session.SavePending();
        }, Long), Is.True, () => $"the save did not end: writes {writesBegun}, {string.Join(" | ", test.Errors)}");
    }

    private void ProcessPackets() => typeof(FieldManager).GetMethod("ProcessPackets", Any)!.Invoke(field, null);

    private void Queue(FieldPacketHandler handler, GameSession from) => field.QueuePacket(handler, from, TestGameSession.Packet(_ => { }));

    [Test]
    public void TimedSave_ReturnsBeforeTheWrite_StoresTheCopiedState() {
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        // Changed after the copy: the next save's.
        session.Currency.Meso = 150;

        WriteBegins();
        Assert.That(test.StoredMeso(), Is.Zero);
        mayWrite.Set();
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.EqualTo(100));

        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(150));
            Assert.That(test.Errors, Is.Empty);
            Assert.That(test.World.Released, Is.EqualTo(test.World.Acquired));
        });
    }

    // Two saves of one character: the second is copied and written after the first is stored, never beside it.
    [Test]
    public void SecondSave_WaitsForTheFirst() {
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        WriteBegins();
        session.Currency.Meso = 200;

        Task second = OnFieldThread(() => session.TimedSaveOnField(field));
        Assert.That(second.Wait(Short), Is.False);
        Assert.That(writesBegun, Is.EqualTo(1));
        mayWrite.Set();
        Assert.That(second.Wait(Long), Is.True);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(test.StoredMeso(), Is.EqualTo(200));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A purchase made while an older copy is being written: its price is not written over by the copy.
    [Test]
    public void PurchaseDuringTheWrite_StoredAfterIt() {
        session.Currency.Meso = 1000;
        session.TimedSaveOnField(field);
        WriteBegins();
        session.Currency.Meso = 400;

        Task<bool> bought = OnFieldThread(() => session.SavePurchase());
        Assert.That(bought.Wait(Short), Is.False);
        mayWrite.Set();
        Assert.That(bought.Wait(Long), Is.True);
        Assert.That(bought.Result, Is.True);
        Assert.That(test.StoredMeso(), Is.EqualTo(400));
        SaveEnds();
        // The row's version is the purchase's, not the older save's: another save stores.
        session.Currency.Meso = 500;
        Assert.That(session.SessionSave(), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(500));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A store of another thread that ends after the copy was made and before it is written: the copy is old, and a new
    // one is written instead of it.
    [Test]
    public void StoreBetweenCopyAndWrite_NewCopyWritten() {
        session.Currency.Meso = 1000;
        FieldInfo otherStores = typeof(GameSession).GetField("otherStores", Any)!;
        bool stored = false;
        session.BeforeWrite = () => {
            if (!stored) {
                stored = true;
                otherStores.SetValue(session, (int) otherStores.GetValue(session)! + 1);
            }
            writesBegun++;
        };
        session.TimedSaveOnField(field);
        session.Currency.Meso = 700;
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(test.StoredMeso(), Is.EqualTo(700));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A logout while a save is being written: the close waits for it, and its own last save is stored after it.
    [Test]
    public void LogoutDuringTheWrite_LastSaveStoredAfterIt() {
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        WriteBegins();
        session.Currency.Meso = 250;

        Task closed = Task.Run(() => session.Dispose());
        Assert.That(closed.Wait(Short), Is.False);
        mayWrite.Set();
        Assert.That(closed.Wait(Long), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(250));
            Assert.That(session.SavePending(), Is.False);
            // The guild and the field player of the test are half set: their own dispose logs.
            Assert.That(test.Errors.Where(error => error.Contains("ave") && !error.Contains("dispos")), Is.Empty);
        });
    }

    // A timed save the database refuses changes nothing in memory and is tried again; the session goes on.
    [Test]
    public void FailedWrite_TriedAgain_TheSessionGoesOn() {
        mayWrite.Set();
        session.Currency.Meso = 100;
        test.FailSave = _ => true;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.Zero);
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        });
        test.FailSave = null;
        session.TimedSaveRetry(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(100));
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        });
    }

    [Test]
    public void FailedWrite_Twice_EndsTheSession() {
        mayWrite.Set();
        test.FailSave = _ => true;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        session.TimedSaveRetry(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
        });
    }

    // The save after a field entry: tried twice at once, then the session is ended.
    [Test]
    public void EntrySaveRefusedOnce_SecondTryStores() {
        mayWrite.Set();
        session.Currency.Meso = 100;
        test.FailSave = _ => Volatile.Read(ref writesBegun) < 2;
        Assert.That(SaveAtEntry(), Is.True);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(test.StoredMeso(), Is.EqualTo(100));
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        });
    }

    [Test]
    public void EntrySaveRefusedTwice_EndsTheSession() {
        mayWrite.Set();
        test.FailSave = _ => true;
        Assert.That(SaveAtEntry(), Is.True);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
            Assert.That(test.Errors, Has.Some.Contains("not stored after a second try"));
        });
    }

    // The commit threw and its mark cannot be read: nothing more of the session is stored, and it is ended.
    [Test]
    public void CommitThrewUnknown_NothingMoreStored() {
        if (Connection == null) {
            Assert.Ignore("a commit needs a real database: set MS2_TEST_GAME_DB");
        }
        mayWrite.Set();
        session.Currency.Meso = 100;
        session.MarkReadFault = () => throw new InvalidOperationException("The mark cannot be read");
        GameStorage.Request.CommitFault = done => {
            if (!done) {
                throw new InvalidOperationException("The commit's answer is lost");
            }
        };
        try {
            session.TimedSaveOnField(field);
        } finally {
            GameStorage.Request.CommitFault = null;
        }
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(session.StoreUnknown, Is.True);
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
            Assert.That(test.StoredMeso(), Is.Zero);
        });
    }

    // Kept by the database though the commit threw: a stored save.
    [Test]
    public void CommitThrewKept_TheSessionGoesOn() {
        if (Connection == null) {
            Assert.Ignore("a commit needs a real database: set MS2_TEST_GAME_DB");
        }
        mayWrite.Set();
        session.Currency.Meso = 100;
        GameStorage.Request.CommitFault = done => {
            if (done) {
                throw new InvalidOperationException("The commit's answer is lost");
            }
        };
        try {
            session.TimedSaveOnField(field);
        } finally {
            GameStorage.Request.CommitFault = null;
        }
        SaveEnds();
        session.Currency.Meso = 200;
        Assert.That(session.SessionSave(), Is.True);
        Assert.Multiple(() => {
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
            Assert.That(test.StoredMeso(), Is.EqualTo(200));
        });
    }

    // The lock is held elsewhere: nothing is written, as before.
    [Test]
    public void LockHeldElsewhere_NothingWritten() {
        mayWrite.Set();
        session.Currency.Meso = 100;
        test.World.LockError = "held";
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.Zero);
            Assert.That(test.World.Released, Is.EqualTo(0).Or.LessThan(test.World.Acquired));
        });
        test.World.LockError = null;
    }

    // What the player asks during the write waits in the field's queue, in order; another player's packets do not.
    [Test]
    public void PacketsWaitForTheSavesEnd_OthersGoOn() {
        using var other = new TestGameSessionScope();
        var handler = new Recorder();
        int seen = 0;
        handler.Run = _ => seen++;
        session.TimedSaveOnField(field);
        Queue(handler, session);
        Queue(handler, other.Session);
        Queue(handler, session);

        ProcessPackets();
        Assert.That(handler.Handled, Is.EqualTo(new[] { other.Session }));
        mayWrite.Set();
        SaveEnds();
        ProcessPackets();
        Assert.Multiple(() => {
            Assert.That(handler.Handled, Is.EqualTo(new[] { other.Session, session, session }));
            Assert.That(seen, Is.EqualTo(3));
        });
        ProcessPackets();
        Assert.That(handler.Handled, Has.Count.EqualTo(3));
    }

    private sealed class TestGameSessionScope : IDisposable {
        public readonly GameSession Session;
        public TestGameSessionScope() {
            Session = Playing(new TestGameSession());
        }
        public void Dispose() => Session.Dispose();
    }

    private bool SaveAtEntry() => (bool) typeof(GameSession).GetMethod("SaveAtEntry", Any)!.Invoke(session, null)!;

    // The field's thread of the test, while the test's own thread looks on.
    private static Task OnFieldThread(Action action) => OnFieldThread(() => {
        action();
        return true;
    });

    private static Task<T> OnFieldThread<T>(Func<T> action) => Task.Run(() => {
        WorldCallDeadline.FieldThread = true;
        try {
            return action();
        } finally {
            WorldCallDeadline.FieldThread = false;
        }
    });
}
