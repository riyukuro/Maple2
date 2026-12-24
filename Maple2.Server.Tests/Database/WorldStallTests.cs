using System;
using System.Linq;
using System.Reflection;
using System.Threading;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A World server that hangs (it runs but answers nothing) is no failed save: nothing is written, a timed save and the
// save after a field entry are made once it answers, a move is refused and the player plays on. Before, each of them
// ended the session, and the close's last save, whose lock call threw, stored nothing at all.
// With MS2_TEST_GAME_DB (the connection string of a scratch MySQL game database) they run on it, else on the in-memory
// store. A server that crashes at a point leaves what the database holds then, which is what each test reads there.
[NonParallelizable]
public class WorldStallTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Elsewhere = 2000062;
    private const int ItemId = 50000331;
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(8);

    private TestGameSession test = null!;
    private GameSession session = null!;
    private FieldManager field = null!;
    private int writesBegun;

    [SetUp]
    public void SetUp() {
        WorldCallDeadline.Reset();
        DbContextOptions? options = Connection == null ? null
            : new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
        test = new TestGameSession(options);
        session = BackgroundSaveTests.Playing(test);
        field = session.Field!;
        FieldInfo queued = typeof(FieldManager).GetField("queuedPackets", Any)!;
        queued.SetValue(field, Activator.CreateInstance(queued.FieldType));
        session.SavesBehind = true;
        session.LockBackoffMs = 0;
        writesBegun = 0;
        session.BeforeWrite = () => Interlocked.Increment(ref writesBegun);
        WorldCallDeadline.FieldThread = true;
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        WorldCallDeadline.Reset();
        WorldCallDeadline.FieldThread = false;
        test.World.LockFault = null;
        test.World.LockError = null;
        test.FailSave = null;
        typeof(GameSession).GetMethod("SettleSaves", Any)!.Invoke(session, null);
        session.Dispose();
    }

    private static RpcException Late() => new(new Status(StatusCode.DeadlineExceeded, "late"));

    // hangs: the ask itself runs out; else the World is known not to answer and nothing is asked.
    private void Hang(bool asked = true) {
        test.World.LockFault = Late();
        if (!asked) {
            WorldCallDeadline.SetSlow(DateTime.UtcNow.AddMinutes(1));
        }
    }

    private void GoesOn() {
        test.World.LockFault = null;
        WorldCallDeadline.Reset();
    }

    // The field's thread runs what is due until the save has ended.
    private void SaveEnds() => Assert.That(SpinWait.SpinUntil(() => {
        field.RunFieldActions();
        return !session.SavePending();
    }, Long), Is.True, () => $"the save did not end: {string.Join(" | ", test.Errors)}");

    // The field's queue, once: what waits for the World is tried.
    private void Later() {
        test.RunFieldQueue();
        SaveEnds();
    }

    private bool SaveAtEntry() => (bool) typeof(GameSession).GetMethod("SaveAtEntry", Any)!.Invoke(session, null)!;

    private bool Closing() => (int) typeof(Maple2.Server.Core.Network.Session).GetField("disconnecting", Any)!.GetValue(session)! == 1;

    private int StoredMap() {
        using var context = new Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).MapId;
    }

    private int StoredAmount(long uid) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().Single(row => row.Id == uid).Amount;
    }

    private void PlaysOn() => Assert.Multiple(() => {
        Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        Assert.That(Closing(), Is.False, () => string.Join(" | ", test.Errors));
        Assert.That(session.DropsPackets, Is.False);
        Assert.That(session.MigrationSaved, Is.False);
        Assert.That(field.Players, Is.Not.Empty);
    });

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    [TestCase(true)]
    [TestCase(false)]
    public void TimedSave_ComesBackOnceTheWorldAnswers(bool asked) {
        Item item = test.Store(TestGameSession.Metadata(ItemId), 3);
        Assume.That(session.Item.Inventory.Add(item, commit: true), Is.True);
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        SaveEnds();

        // The state the hang falls into: half the stack sold.
        session.Currency.Meso = 250;
        session.Item.Inventory.Get(item.Uid)!.Amount = 1;
        Hang(asked);
        session.TimedSaveOnField(field);
        Assert.That(session.SavePending(), Is.EqualTo(asked), "a World known not to answer makes no packet wait");
        SaveEnds();
        for (int i = 0; i < 5; i++) {
            Later();
        }
        // A crash here: the state of the last save, whole.
        Assert.Multiple(() => {
            Assert.That((test.StoredMeso(), StoredAmount(item.Uid)), Is.EqualTo((100, 3)));
            if (!asked) {
                Assert.That(writesBegun, Is.EqualTo(1), "a copy was made while the World is known not to answer");
            }
        });
        PlaysOn();

        GoesOn();
        // A crash in the write: nothing of it is kept.
        (long, int) inWrite = default;
        session.BeforeWrite = () => inWrite = (test.StoredMeso(), StoredAmount(item.Uid));
        Later();
        Later();
        Assert.Multiple(() => {
            Assert.That(inWrite, Is.EqualTo((100, 3)));
            // And after it: the new state, whole.
            Assert.That((test.StoredMeso(), StoredAmount(item.Uid)), Is.EqualTo((250, 1)));
        });
        PlaysOn();
    }

    // Each ask that got no answer is given back under its own token: the World may carry it out later.
    [Test]
    public void AnUnansweredAsk_IsGivenBack() {
        Hang();
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That(SpinWait.SpinUntil(() => !test.World.GivenBack.IsEmpty, Long), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.World.AskedTokens[^1], Is.Not.Zero);
            Assert.That(test.World.GivenBack, Is.EqualTo(new[] { test.World.AskedTokens[^1] }));
            Assert.That(test.World.Released, Is.Zero);
        });
    }

    // A lock another server holds is as strict as before, also right after a hang: two tries, then the session ends.
    [Test]
    public void AHeldLock_StillEndsTheSession() {
        Hang();
        session.TimedSaveOnField(field);
        SaveEnds();
        GoesOn();
        test.World.LockError = "held";
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        SaveEnds();
        session.TimedSaveRetry(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(Closing(), Is.True);
            Assert.That(test.Errors, Has.Some.Contains("held elsewhere"));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void TheSaveAfterAFieldEntry_IsMadeLater(bool behind) {
        session.SavesBehind = behind;
        session.Currency.Meso = 100;
        Hang();
        Assert.That(SaveAtEntry(), Is.True);
        SaveEnds();
        PlaysOn();
        Assert.That(test.StoredMeso(), Is.Zero);
        GoesOn();
        Later();
        Later();
        Assert.That(test.StoredMeso(), Is.EqualTo(100));
        PlaysOn();
    }

    // Refused with the client's "server not found" box; the character stays where it is, and so do its later saves.
    [TestCase(true, true)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(false, false)]
    public void AMove_IsRefused_ThePlayerStays(bool asked, bool behind) {
        session.SavesBehind = behind;
        int map = session.Player.Value.Character.MapId;
        Hang(asked);
        session.Migrate(Elsewhere);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Hex(MigrationPacket.GameToGameError(MigrationError.s_move_err_no_server))));
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(map));
        });
        PlaysOn();

        GoesOn();
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That((test.StoredMeso(), StoredMap()), Is.EqualTo((100, map)));
        session.Migrate(Elsewhere);
        SaveEnds();
        Assert.That(test.World.Moves.Single().MapId, Is.EqualTo(Elsewhere), "the next one goes");
    }

    // The World stops answering between the move's save and its answer to the move.
    [Test]
    public void AMove_WhoseAnswerNeverComes_IsRefused() {
        int map = session.Player.Value.Character.MapId;
        test.World.MoveError = Late();
        session.Migrate(Elsewhere);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Hex(MigrationPacket.GameToGameError(MigrationError.s_move_err_no_server))));
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(map));
        });
        PlaysOn();
    }

    // To the character list: refused in the save or in the World's answer, the client shows its box and stays.
    [TestCase(true)]
    [TestCase(false)]
    public void AQuitToTheCharacterList_IsRefused_ThePlayerStays(bool inTheSave) {
        int map = session.Player.Value.Character.MapId;
        session.Player.Value.Character.ReturnMaps.Push(Elsewhere);
        if (inTheSave) {
            Hang();
        } else {
            test.World.MoveError = Late();
        }
        new QuitHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => writer.WriteBool(false)));
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Hex(MigrationPacket.GameToLoginError(MigrationError.s_move_err_no_server))));
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(map));
        });
        PlaysOn();
    }

    // The close's save has no later: it is made without the lock when the World answers nothing all the while (as for a
    // lock that stays held), and writes nothing once another session has entered the account.
    [TestCase(false)]
    [TestCase(true)]
    public void TheLastSave_IsStored_UnlessTheAccountWasEnteredAgain(bool enteredAgain) {
        session.Currency.Meso = 100;
        Hang();
        if (enteredAgain) {
            using GameStorage.Request db = test.Storage.Context();
            db.BeginTransaction();
            db.ClaimSession(test.AccountId);
            db.Commit();
        }
        Assert.That(test.StoredMeso(), Is.Zero); // a crash before it: the last save's state
        session.Dispose();
        Assert.That(test.StoredMeso(), Is.EqualTo(enteredAgain ? 0 : 100));
    }

    // A World that answers again in time gives the lock, and the last save is made under it.
    [Test]
    public void TheLastSave_WaitsForTheWorld() {
        session.Currency.Meso = 100;
        session.LockBackoffMs = 20;
        Hang();
        int asks = 0, released = test.World.Released;
        test.World.OnAcquire = () => {
            if (++asks == 3) {
                test.World.LockFault = null;
            }
        };
        session.Dispose();
        Assert.Multiple(() => {
            Assert.That(asks, Is.EqualTo(3));
            Assert.That(test.StoredMeso(), Is.EqualTo(100));
            Assert.That(test.World.Released, Is.EqualTo(released + 1));
            Assert.That(test.Errors, Has.None.Contains("without the account lock"));
        });
    }

    // A purchase is refused as for a reset being stored: what the caller took goes back, nothing is stored, and the
    // caller may ask again later. Bought again after the hang it is stored once.
    [Test]
    public void APurchase_IsRefused_AndGivenBack() {
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        SaveEnds();
        Hang();
        session.Currency.Meso = 40;
        int rows = 0;
        bool stored = session.TrySavePurchase(_ => ++rows > 0, () => session.Currency.Meso = 100, out bool later);
        Assert.Multiple(() => {
            Assert.That((stored, later, rows), Is.EqualTo((false, true, 0)));
            Assert.That(session.Currency.Meso, Is.EqualTo(100));
            Assert.That(test.StoredMeso(), Is.EqualTo(100)); // a crash here: neither the price nor the item
        });
        PlaysOn();

        GoesOn();
        session.Currency.Meso = 40;
        Assert.That(session.TrySavePurchase(_ => ++rows > 0, () => session.Currency.Meso = 100, out _), Is.True);
        Assert.That((test.StoredMeso(), rows), Is.EqualTo((40, 1)));
    }

    // A purchase whose caller goes on whatever the store answers comes back until it is stored, once.
    [TestCase(false)]
    [TestCase(true)]
    public void APurchaseThatIsKept_IsStoredLater_Once(bool refund) {
        session.Currency.Meso = 40;
        Hang();
        int rows = 0;
        Assert.That(refund ? session.SaveRefund() : session.SavePurchase(_ => rows++), Is.False);
        Later();
        Later();
        Assert.That((test.StoredMeso(), rows), Is.EqualTo((0, 0)));
        GoesOn();
        Later();
        Later();
        Later();
        Assert.That((test.StoredMeso(), rows), Is.EqualTo((40, refund ? 0 : 1)));
        PlaysOn();
    }

    // A World that is silent for so long that every lock it granted has expired counts as one that is down: what the
    // session stores while it plays goes on without the lock, so a crash in a long hang loses minutes, not all of it.
    [Test]
    public void ALongHang_StoresWithoutTheLock() {
        Silent(TimeSpan.FromSeconds(30));
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        Later();
        Later();
        Assert.That(test.StoredMeso(), Is.Zero, "not yet: a lock may still be held");

        Silent(WorldCallDeadline.SilentLimit + TimeSpan.FromSeconds(1));
        int asked = test.World.Acquired, released = test.World.Released;
        Later();
        Later();
        Assert.That(test.StoredMeso(), Is.EqualTo(100), "the save put off is made");

        // And the ones after it, with a purchase's rows and a price given back.
        session.Currency.Meso = 90;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.EqualTo(90));
        session.Currency.Meso = 40;
        int rows = 0;
        Assert.That(session.TrySavePurchase(_ => ++rows > 0, () => session.Currency.Meso = 90, out _), Is.True);
        Assert.That((test.StoredMeso(), rows), Is.EqualTo((40, 1)));
        session.Currency.Meso = 60;
        Assert.That(session.SaveRefund(), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(60));
            Assert.That((test.World.Acquired, test.World.Released), Is.EqualTo((asked, released)), "the World was asked");
        });
        PlaysOn();

        // The move needs the World itself.
        session.Migrate(Elsewhere);
        SaveEnds();
        Assert.That(test.World.Moves, Is.Empty);
        PlaysOn();
    }

    // Without the lock the claim alone decides: the account entered on another server since, nothing is written.
    [Test]
    public void ALongHang_StoresNothing_OnceTheAccountWasEnteredAgain() {
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        SaveEnds();
        Silent(WorldCallDeadline.SilentLimit + TimeSpan.FromSeconds(1));
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginTransaction();
            db.ClaimSession(test.AccountId);
            db.Commit();
        }
        session.Currency.Meso = 500;
        int rows = 0;
        Assert.That(session.TrySavePurchase(_ => ++rows > 0, () => { }, out _), Is.False);
        session.TimedSaveOnField(field);
        SaveEnds();
        session.TimedSaveRetry(field);
        SaveEnds();
        Assert.Multiple(() => {
            Assert.That((test.StoredMeso(), rows), Is.EqualTo((100, 0)));
            Assert.That(Closing(), Is.True, "the old session is ended");
        });
    }

    // This server stood still itself with the lock in hand: the lock expired, the account was entered elsewhere, and the
    // save goes on. The claim refuses it, whoever holds the lock by then.
    [TestCase(true)]
    [TestCase(false)]
    public void ASaveThatStoodStill_WritesNothing_OnceTheAccountWasEnteredAgain(bool behind) {
        session.SavesBehind = behind;
        session.Currency.Meso = 100;
        test.World.OnAcquire = () => {
            test.World.OnAcquire = null;
            using GameStorage.Request db = test.Storage.Context();
            db.BeginTransaction();
            db.ClaimSession(test.AccountId);
            db.Commit();
        };
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.Zero);
        session.Dispose();
        Assert.That(test.StoredMeso(), Is.Zero, "nor does its last save");
    }

    // Without the lock the database keeps a store and an entry elsewhere apart, in both orders: an entry that comes
    // while a store writes waits and loads what it stored; a store that comes while an entry loads writes nothing.
    [Test]
    public void AStoreWithoutTheLock_AndAnEntry_GoOneAfterTheOther() {
        Assume.That(Connection, Is.Not.Null, "a database with row locks");
        Silent(WorldCallDeadline.SilentLimit + TimeSpan.FromSeconds(1));
        session.Currency.Meso = 100;
        System.Threading.Tasks.Task<long>? entry = null;
        Assert.That(session.TrySavePurchase(_ => {
            entry = System.Threading.Tasks.Task.Run(() => {
                using GameStorage.Request db = test.Storage.Context();
                db.BeginTransaction();
                db.ClaimSession(test.AccountId);
                using var context = new Ms2Context(test.Options);
                long meso = context.Character.AsNoTracking().Single(row => row.Id == test.CharacterId).Currency.Meso;
                db.Commit();
                return meso;
            });
            Assert.That(entry.Wait(TimeSpan.FromMilliseconds(500)), Is.False, "the entry went on beside the store");
            return true;
        }, () => { }, out _), Is.True);
        Assert.That(entry!.Wait(Long), Is.True);
        Assert.That(entry.Result, Is.EqualTo(100));

        // The other order: another entry holds the account's row while the old session stores.
        session.Currency.Meso = 900;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginTransaction();
            db.ClaimSession(test.AccountId);
            session.TimedSaveOnField(field);
            Thread.Sleep(300);
            db.Commit();
        }
        SaveEnds();
        Assert.That(test.StoredMeso(), Is.EqualTo(100));
    }

    private void Silent(TimeSpan time) {
        Hang();
        WorldCallDeadline.Reset();
        WorldCallDeadline.SetSlow(DateTime.UtcNow.AddMinutes(1), since: DateTime.UtcNow - time);
    }

    // The World goes on near the end of the last save's wait, and the lock is another holder's then: what is left of the
    // time is waited, not all of it again (a login that kicked the session waits for its close).
    [Test]
    public void TheLastSave_WaitsOnce_ForTheWorldAndAHeldLock() {
        session.Currency.Meso = 100;
        session.LockBackoffMs = 10;
        Hang();
        int held = 0;
        long half = Environment.TickCount64 + GameSession.LastSaveLockTries * session.LockBackoffMs / 2;
        test.World.OnAcquire = () => {
            if (Environment.TickCount64 >= half) {
                test.World.LockFault = null;
                test.World.LockError = "held";
                held++;
            }
        };
        session.Dispose();
        Assert.Multiple(() => {
            Assert.That(held, Is.InRange(5, GameSession.LastSaveLockTries / 2 + 1));
            Assert.That(test.StoredMeso(), Is.EqualTo(100));
        });
    }

    // The connection goes while the World carries the ask out: the lock it took is given back, not left to its 30 s.
    [Test]
    public void AnAskWhoseConnectionBroke_IsGivenBack() {
        test.World.LockFault = new RpcException(new Status(StatusCode.Unavailable, "connection reset"));
        session.Currency.Meso = 100;
        session.TimedSaveOnField(field);
        SaveEnds();
        Assert.That(SpinWait.SpinUntil(() => !test.World.GivenBack.IsEmpty, Long), Is.True);
        Assert.Multiple(() => {
            Assert.That(test.World.GivenBack, Is.EqualTo(new[] { test.World.AskedTokens[^1] }));
            Assert.That(test.StoredMeso(), Is.EqualTo(100), "a World that is down holds no save up");
        });
    }

    // A room whose time ran out while the World hangs: the player's way out is refused. The room stays with the player
    // in it, and the move is made again, once the World answers. Before, the field ended with the player inside.
    [TestCase(false)]
    [TestCase(true)]
    public void ARoomThatEnds_KeepsThePlayer_UntilTheMoveGoes(bool worldRefuses) {
        // The test's field has no loop to end: its Dispose is taken as run.
        typeof(FieldManager).GetField("disposing", Any)!.SetValue(field, 1);
        if (worldRefuses) {
            test.World.MoveError = new RpcException(new Status(StatusCode.Unavailable, "gone"));
        } else {
            Hang();
        }
        bool Close() => field.CloseRoom(player => player.Session.Migrate(Elsewhere));
        Assert.That(Close(), Is.False);
        SaveEnds();
        for (int i = 0; i < 3; i++) {
            Assert.That(Close(), Is.False, "the field ends with the player in it");
            Later();
        }
        PlaysOn();
        if (worldRefuses) {
            test.World.MoveError = null;
        } else {
            Assert.That(test.World.Moves, Is.Empty);
        }

        GoesOn();
        test.World.Moves.Clear();
        Later();
        Later();
        Assert.Multiple(() => {
            Assert.That(test.World.Moves.Select(move => move.MapId), Is.EqualTo(new[] { Elsewhere }), "sent out, once");
            Assert.That(session.SentOut, Is.False);
        });
        Assert.That(SpinWait.SpinUntil(() => field.Players.IsEmpty, Long), Is.True);
        Assert.That(Close(), Is.True);
    }

    // While the World is known not to answer the way out is not tried: each try would show the client's error box.
    [Test]
    public void AWayOut_IsNotTried_WhileTheWorldIsKnownNotToAnswer() {
        Hang(asked: false);
        test.TakeSent();
        session.SendOut(() => session.Migrate(Elsewhere));
        SaveEnds();
        for (int i = 0; i < 5; i++) {
            Later();
        }
        string box = Hex(MigrationPacket.GameToGameError(MigrationError.s_move_err_no_server));
        Assert.That(test.TakeSent().Select(Convert.ToHexString).Count(packet => packet == box), Is.EqualTo(1));
        Assert.That(session.SentOut, Is.True);
        GoesOn();
        Later();
        Later();
        Assert.That(test.World.Moves.Single().MapId, Is.EqualTo(Elsewhere));
    }

    // A move that is refused for good (no such map) is not made again.
    [Test]
    public void AWayOutToNoMap_IsMadeOnce() {
        int tries = 0;
        session.SendOut(() => tries++);
        Later();
        Later();
        Assert.That((tries, session.SentOut), Is.EqualTo((1, false)));
        PlaysOn();
    }

    // The announces of a field entry ask the World: one that does not answer costs the announce, not the entry.
    [TestCase(StatusCode.DeadlineExceeded)]
    [TestCase(StatusCode.Unavailable)]
    public void TheAnnouncesOfAFieldEntry_DoNotEndIt(StatusCode status) {
        test.World.TimeEventFailure = new RpcException(new Status(status, "hangs"));
        Assert.Multiple(() => {
            Assert.DoesNotThrow(() => session.AnnounceOpenGlobalPortal());
            Assert.DoesNotThrow(() => session.AnnounceOpenFieldWar());
        });
    }
}
