using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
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
    internal static GameSession Playing(TestGameSession test) {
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

    // An item whose row is gone is left out of the copy's write; it leaves the bag when the save has ended, on the
    // field's thread.
    [Test]
    public void ItemWhoseRowIsGone_LeavesTheBagWithTheSavesEnd() {
        Item item = test.Store(TestGameSession.Metadata(50000331), 3);
        Assume.That(session.Item.Inventory.Add(item, commit: true), Is.True);
        mayWrite.Set();
        session.TimedSaveOnField(field);
        SaveEnds();
        using (var context = new Ms2Context(test.Options)) {
            context.Item.Remove(context.Item.AsTracking().Single(row => row.Id == item.Uid));
            context.SaveChanges();
        }
        session.Item.Inventory.Get(item.Uid)!.Amount = 2;
        session.Currency.Meso = 170;

        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(item.Uid), Is.Null);
            Assert.That(test.StoredMeso(), Is.EqualTo(170), "the rest is stored");
        });
    }

    // Two saves of one character: the second is copied and written after the first is stored, never beside it.
    // The mark of a counted guild join is on the member's row: written with the copy, and not again by later saves.
    [Test]
    public void CountedGuildJoin_IsMarkedWithTheCopy() {
        long guildId;
        using (GameStorage.Request db = test.Storage.Context()) {
            guildId = db.CreateGuild("g" + Guid.NewGuid().ToString("N")[..8], session.CharacterId)!.Id;
            Assert.That(db.GuildJoinCounted(guildId, session.CharacterId), Is.False);
        }
        var join = new GuildManager.GuildJoin(guildId) { ToStore = true };
        session.Guild = (GuildManager) RuntimeHelpers.GetUninitializedObject(typeof(GuildManager));
        typeof(GuildManager).GetProperty(nameof(GuildManager.Join))!.SetValue(session.Guild, join);
        try {
            session.TimedSaveOnField(field);
            WriteBegins();
            Assert.That(Counted(), Is.False, "written on the field's thread");
            Assert.That(join.ToStore, Is.True, "taken as stored before the write");
            mayWrite.Set();
            SaveEnds();
            Assert.That(Counted(), Is.True, "not stored");
            Assert.That(join.ToStore, Is.False, "stored again by the next save");
        } finally {
            session.Guild = null!;
            // The storage deletes by query, which the in-memory store does through a second context.
            Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = _ => new Ms2Context(test.Options);
            using (GameStorage.Request db = test.Storage.Context()) {
                db.DeleteGuild(guildId);
            }
            Z.EntityFramework.Extensions.EntityFrameworkManager.ContextFactory = null;
        }

        bool Counted() {
            using GameStorage.Request db = test.Storage.Context();
            return db.GuildJoinCounted(guildId, session.CharacterId);
        }
    }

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

    private const int Elsewhere = 2000062;

    // The batch looks at a save that was written and runs its end. When that throws, the batch goes on: thrown out of it,
    // the next update handled every packet of the batch again, those of the other players too.
    [Test]
    public void AThrowAtTheEndOfASave_NoPacketIsHandledTwice() {
        GameSession other = Playing(new TestGameSession());
        var recorder = new Recorder();
        FieldInfo thread = typeof(FieldManager).GetField("thread", Any)!;
        object? before = thread.GetValue(field);
        thread.SetValue(field, Thread.CurrentThread);
        try {
            bool threw = false;
            session.BeforeFollow = () => {
                session.BeforeFollow = null;
                threw = true;
                throw new InvalidOperationException("test");
            };
            session.TimedSaveOnField(field);
            WriteBegins();
            mayWrite.Set();
            Queue(recorder, session);
            for (int i = 0; i < 500 && !threw; i++) {
                recorder.Handled.Clear();
                Queue(recorder, other);
                Assert.DoesNotThrow(ProcessPackets);
                Thread.Sleep(10);
            }
            Assert.That(threw, Is.True);
            ProcessPackets();
            Assert.Multiple(() => {
                Assert.That(recorder.Handled.Count(handled => handled == other), Is.EqualTo(1));
                Assert.That(recorder.Handled.Count(handled => handled == session), Is.EqualTo(1));
            });
        } finally {
            thread.SetValue(field, before);
        }
    }

    // The close of a move runs on a thread of its own.
    private void Closed() => Assert.That(session.WaitDisposed(Long), Is.True, "the close did not end");

    private int StoredMap() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).MapId;
    }

    // A move to another server: the field goes on while its save is written, and the World is asked once it is stored.
    [Test]
    public void Move_IsAskedOnceItsSaveIsStored() {
        session.Currency.Meso = 100;
        session.Migrate(Elsewhere);
        WriteBegins();
        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        });
        mayWrite.Set();
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.World.Moves.Single().MapId, Is.EqualTo(Elsewhere));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.GameToGame));
            // Left at once, by the field's thread.
            Assert.That(field.Players, Is.Empty);
        });
        Closed();
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(100));
            Assert.That(StoredMap(), Is.EqualTo(Elsewhere));
            Assert.That(writesBegun, Is.EqualTo(1));
        });
    }

    // What the field gives the player while the move's save is written is stored before the move is asked for.
    [TestCase(false)]
    [TestCase(true)]
    public void Move_WhatChangedDuringTheWriteIsStored(bool counted) {
        session.Currency.Meso = 100;
        session.Migrate(Elsewhere);
        WriteBegins();
        if (counted) {
            session.StateChanged();
        } else {
            session.Currency.Meso = 250;
        }
        mayWrite.Set();
        SaveEnds();
        Closed();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(test.World.Moves, Has.Count.EqualTo(1));
            Assert.That(test.StoredMeso(), Is.EqualTo(counted ? 100 : 250));
        });
    }

    // What the field gives without a count of its own (StateChanged) is stored before the move too: nothing is stored
    // after it.
    [TestCase("token")]
    [TestCase("mastery")]
    [TestCase("rest exp")]
    [TestCase("death")]
    [TestCase("revives")]
    [TestCase("premium")]
    public void Move_WhatTheFieldGaveUncountedIsStored(string what) {
        var account = session.Player.Value.Account;
        var character = session.Player.Value.Character;
        session.Migrate(Elsewhere);
        WriteBegins();
        switch (what) {
            case "token":
                session.Player.Value.Currency.MesoToken += 7;
                break;
            case "mastery":
                character.Mastery.Fishing += 7;
                break;
            case "rest exp":
                character.RestExp += 7;
                break;
            case "death":
                character.DeathCount++;
                break;
            case "revives":
                session.Config.InstantReviveCount++;
                break;
            case "premium":
                account.PremiumTime += 3600;
                break;
        }
        mayWrite.Set();
        SaveEnds();
        Closed();
        Assert.Multiple(() => {
            Assert.That(writesBegun, Is.EqualTo(2));
            Assert.That(test.World.Moves, Has.Count.EqualTo(1));
        });
        if (what == "rest exp") {
            using var context = new Ms2Context(test.Options);
            Assert.That(context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Experience.RestExp, Is.EqualTo(character.RestExp));
        }
    }

    // Refused by the World after the save: the player plays on here, and the next save stores the map they are on.
    [Test]
    public void Move_RefusedByTheWorld_PlaysOn() {
        int map = session.Player.Value.Character.MapId;
        test.World.MoveError = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "refused"));
        mayWrite.Set();
        session.Migrate(Elsewhere);
        bool? went = null;
        Assert.That(session.WhenMoveEnds(answer => went = answer), Is.True);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(went, Is.False);
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(map));
            Assert.That(field.Players, Is.Not.Empty);
        });
        session.Currency.Meso = 300;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(300));
            Assert.That(StoredMap(), Is.EqualTo(map));
        });
    }

    // What a move does once its save is stored fails with something else than the World's refusal: the player plays on
    // here, and is not left with the flags of one that went (its packets dropped, nothing stored any more).
    [Test]
    public void Move_ThatFailsAfterItsSave_PlaysOn() {
        bool undone = false, refused = false;
        mayWrite.Set();
        session.SaveForMove(() => undone = true, stored: () => throw new InvalidOperationException("the move failed"), refused: () => refused = true);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(session.MigrationSaved, Is.False);
            Assert.That(session.MoveStored, Is.False);
            Assert.That(session.DropsPackets, Is.False);
            Assert.That(undone, Is.True);
            Assert.That(refused, Is.True, "the client still waits for the move");
        });
        session.Currency.Meso = 300;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.EqualTo(300));
    }

    // A save that does not store moves nobody: the session is ended, as before.
    [Test]
    public void Move_SaveNotStored_IsNotAsked() {
        int map = session.Player.Value.Character.MapId;
        test.FailSave = _ => true;
        mayWrite.Set();
        session.Migrate(Elsewhere);
        SaveEnds();
        Closed();
        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(map));
            Assert.That(writesBegun, Is.GreaterThanOrEqualTo(2));
        });
    }

    // The connection drops while the move's save is written: no move, and the last save stores the map the player is on.
    [Test]
    public void Move_ClosedDuringTheWrite_StaysHere() {
        int map = session.Player.Value.Character.MapId;
        session.Currency.Meso = 100;
        session.Migrate(Elsewhere);
        bool? went = null;
        session.WhenMoveEnds(answer => went = answer);
        WriteBegins();
        Task close = Task.Run(session.Dispose);
        Assert.That(SpinWait.SpinUntil(() => session.CloseBegun, Long), Is.True);
        session.Currency.Meso = 400;
        mayWrite.Set();
        Assert.That(SpinWait.SpinUntil(() => {
            field.RunFieldActions();
            return close.IsCompleted;
        }, Long), Is.True);
        Assert.Multiple(() => {
            Assert.That(went, Is.False);
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(StoredMap(), Is.EqualTo(map));
            Assert.That(test.StoredMeso(), Is.EqualTo(400));
        });
    }

    // The connection drops after the move's save was written, just before the move is given up: the last save waits for
    // that, and does not take what the move stored for the last state.
    [Test]
    public void Move_ClosedAsItsSaveEnds_LastStateIsStored() {
        int map = session.Player.Value.Character.MapId;
        session.Currency.Meso = 100;
        session.Migrate(Elsewhere);
        WriteBegins();
        Task? close = null;
        session.BeforeFollow = () => {
            session.BeforeFollow = null;
            session.Currency.Meso = 400;
            close = Task.Run(session.Dispose);
            Assert.That(SpinWait.SpinUntil(() => session.CloseBegun, Long), Is.True);
            Assert.That(close.Wait(Short), Is.False, "closed before the move was given up");
        };
        mayWrite.Set();
        SaveEnds();
        Assert.That(SpinWait.SpinUntil(() => {
            field.RunFieldActions();
            return close!.IsCompleted;
        }, Long), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(StoredMap(), Is.EqualTo(map));
            Assert.That(test.StoredMeso(), Is.EqualTo(400));
        });
    }

    // A second move or field change waits for the first one's answer, and a player who left goes nowhere else.
    [Test]
    public void Move_ASecondOneAfterItGoesNowhere() {
        mayWrite.Set();
        session.Migrate(Elsewhere);
        bool? went = null;
        session.WhenMoveEnds(answer => went = answer);
        session.Migrate(2000023);
        Assert.Multiple(() => {
            Assert.That(went, Is.True);
            Assert.That(test.World.Moves.Single().MapId, Is.EqualTo(Elsewhere));
            Assert.That(session.PrepareField(2000023), Is.False);
            // What the first one stored stands: the close writes nothing over it.
            Assert.That(session.MigrationSaved, Is.True);
            Assert.That(session.FieldChangeMigrated, Is.True);
        });
        Closed();
        Assert.That(StoredMap(), Is.EqualTo(Elsewhere));
    }

    // A second move asked for while the first is still saved starts from where the player is once the first is refused.
    [Test]
    public void Move_ASecondOneAfterARefusedOne_KeepsThePlace() {
        int map = session.Player.Value.Character.MapId;
        test.World.MoveError = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "refused"));
        mayWrite.Set();
        session.Migrate(Elsewhere);
        session.Migrate(2000023);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.World.Moves.Select(move => move.MapId), Is.EqualTo(new[] { Elsewhere, 2000023 }));
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(map));
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        });
    }

    // A move with a held fare is decided before it returns: its caller gives the fare back when it was not taken.
    [Test]
    public void Move_WithAFare_IsDecidedAtOnce() {
        mayWrite.Set();
        bool paid = false;
        session.Migrate(Elsewhere, beforeMove: () => paid = true, moveUndone: () => paid = false);
        Assert.Multiple(() => {
            Assert.That(paid, Is.True);
            Assert.That(session.SavePending(), Is.False);
            Assert.That(test.World.Moves, Has.Count.EqualTo(1));
        });
        Closed();
    }

    // A server stop returns once the last save of a session that closes on another thread is written.
    [Test]
    public void ServerStop_WaitsForTheLastSave() {
        var server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server,
            new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session });
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        WriteBegins();
        session.Currency.Meso = 500;
        Task close = OnFieldThread(session.Dispose);
        Assert.That(SpinWait.SpinUntil(() => session.CloseBegun, Long), Is.True);
        Task stop = Task.Run(server.CloseSessions);
        Assert.That(stop.Wait(Short), Is.False, "stopped during the write");
        mayWrite.Set();
        Assert.That(SpinWait.SpinUntil(() => {
            field.RunFieldActions();
            return stop.IsCompleted;
        }, Long), Is.True);
        Assert.That(test.StoredMeso(), Is.EqualTo(500));
        Assert.That(close.Wait(Long), Is.True);
    }

    // One session whose close waits (here for its last save) does not keep the stop from closing the ones after it.
    [Test]
    public void ServerStop_AStuckClose_HoldsUpNoOther() {
        using var stuck = new TestGameSessionScope();
        using var free = new ManualResetEventSlim();
        stuck.Test.FailSave = _ => {
            free.Wait(Long);
            return false;
        };
        var server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        // The stuck one comes first in the dictionary's order.
        var playing = new ConcurrentDictionary<long, GameSession> { [session.CharacterId] = session };
        playing[0] = stuck.Session;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, playing);
        Assert.That(playing.Values.First(), Is.SameAs(stuck.Session));
        session.Currency.Meso = 500;
        mayWrite.Set();
        FieldManager stuckField = stuck.Session.Field!;
        Task stop = Task.Run(server.CloseSessions);
        try {
            Assert.That(SpinWait.SpinUntil(() => {
                field.RunFieldActions();
                stuckField.RunFieldActions();
                return session.WaitDisposed(TimeSpan.Zero);
            }, Long / 2), Is.True, "the stuck close held it up");
            Assert.That(stop.IsCompleted, Is.False, "stopped beside the stuck close");
            Assert.That(test.StoredMeso(), Is.EqualTo(500));
        } finally {
            free.Set();
            SpinWait.SpinUntil(() => {
                field.RunFieldActions();
                stuckField.RunFieldActions();
                return stop.IsCompleted;
            }, Long);
        }
        Assert.That(stop.IsCompletedSuccessfully, Is.True);
    }

    // SaveSoon while another save is still being written: the field's thread does not wait for that write, and the save
    // comes after it.
    [Test]
    public void SaveSoon_DuringAWrite_DoesNotHoldTheField() {
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        WriteBegins();
        session.Currency.Meso = 150;
        session.SaveSoon();

        var longest = TimeSpan.Zero;
        long end = Environment.TickCount64 + 2500;
        while (Environment.TickCount64 < end) {
            var turn = System.Diagnostics.Stopwatch.StartNew();
            field.Scheduler.InvokeAll();
            longest = turn.Elapsed > longest ? turn.Elapsed : longest;
            Thread.Sleep(20);
        }
        Assert.That(longest, Is.LessThan(TimeSpan.FromSeconds(1)));
        Assert.That(writesBegun, Is.EqualTo(1));

        mayWrite.Set();
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.EqualTo(100));
        Assert.That(SpinWait.SpinUntil(() => {
            field.Scheduler.InvokeAll();
            return Volatile.Read(ref writesBegun) > 1;
        }, Long), Is.True, "no save after the write");
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.EqualTo(150));
    }

    // SaveSoon: calls made together share one save, about a second later; one whose session left the field makes none.
    [TestCase(false, 1)]
    [TestCase(true, 0)]
    public void SaveSoon_SavesOnce(bool left, int writes) {
        mayWrite.Set();
        session.Currency.Meso = 100;
        session.SaveSoon();
        session.SaveSoon();
        field.Scheduler.InvokeAll();
        Assert.That(writesBegun, Is.Zero, "saved at once");
        if (left) {
            test.EnterMap(TestGameSession.Map(2000001));
        }

        SpinWait.SpinUntil(() => {
            field.Scheduler.InvokeAll();
            return Volatile.Read(ref writesBegun) > 0;
        }, left ? TimeSpan.FromSeconds(2) : Long);
        SaveEnds();
        field.Scheduler.InvokeAll();
        SaveEnds();

        Assert.That(writesBegun, Is.EqualTo(writes));
        Assert.That(test.StoredMeso(), Is.EqualTo(left ? 0 : 100));
    }

    private sealed class TestGameSessionScope : IDisposable {
        public readonly TestGameSession Test = new();
        public readonly GameSession Session;
        public TestGameSessionScope() {
            Session = Playing(Test);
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
