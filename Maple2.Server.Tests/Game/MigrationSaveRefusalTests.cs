using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Maple2.Model.Enum;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools.Scheduler;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// A move whose save does not store is not made (GameSession.MigrationSave): the client was sent to a server that
// loaded the last stored state, while the items made since were stored at once and the ones used up were not. The
// save is tried twice; a second failure ends the session, as a failed SessionSave does, and asks the World for no move.
public class MigrationSaveRefusalTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int Target = 2000062;

    private static bool Ended(GameSession session) =>
        (int) typeof(Maple2.Server.Core.Network.Session).GetField("disconnecting", Any)!.GetValue(session)! == 1;

    // The quit ends the session on another thread, once the handler is over.
    private static bool Ends(GameSession session) => SpinWait.SpinUntil(() => Ended(session), TimeSpan.FromSeconds(10));

    // A session whose saves run (TestGameSession marks the move's save as made).
    internal static GameSession Live(TestGameSession test) {
        GameSession session = test.Start();
        test.SavingConfig(session);
        typeof(GameSession).GetField("preMigrationSaved", Any)!.SetValue(session, false);
        session.State = SessionState.Connected;
        test.TakeSent();
        return session;
    }

    // As Live, with the session's Dispose run whole (the last save and the World's offline update), as
    // SessionCloseSaveTests sets it up.
    private static GameSession Closable(TestGameSession test) {
        GameSession session = Live(test);
        MakeClosable(session);
        return session;
    }

    internal static void MakeClosable(GameSession session) {
        var server = (GameServer) typeof(GameSession).GetField("server", Any)!.GetValue(session)!;
        var sessions = new ConcurrentDictionary<long, GameSession>();
        sessions[session.CharacterId] = session;
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        typeof(GameServer).GetField("mutex", Any)!.SetValue(server, new object());
        typeof(GameServer).GetField("connectingSessions", Any)!.SetValue(server, new HashSet<GameSession>());
        session.GroupChats = new ConcurrentDictionary<int, GroupChatManager>();
        session.Clubs = new ConcurrentDictionary<long, ClubManager>();
        typeof(GameSession).GetField(nameof(GameSession.ItemLockStaging), Any)!.SetValue(session, new long[18]);
        typeof(GameSession).GetField(nameof(GameSession.DismantleStaging), Any)!.SetValue(session, new (long Uid, int Amount)[100]);
        typeof(GameSession).GetField(nameof(GameSession.Scheduler), Any)!.SetValue(session, new EventQueue(Serilog.Log.Logger));
        session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
        typeof(GameSession).GetField("gameDisposeState", Any)!.SetValue(session, 0);
        // Off the map: the harness field is only half built, and the moves and the save need none.
        session.Field = null;
    }

    // Every save throws, or only the first `times` ones.
    private static void FailSaves(TestGameSession test, int times = int.MaxValue) {
        int failed = 0;
        test.FailSave = _ => failed++ < times;
    }

    [Test]
    public void FailedSave_IsFalse_AndEndsTheSession() {
        var test = new TestGameSession();
        GameSession session = Live(test);
        FailSaves(test);

        Assert.That(session.MigrationSave(), Is.False);
        Assert.Multiple(() => {
            Assert.That(session.MigrationSaved, Is.False, "the session's next save is made");
            Assert.That(session.DropsPackets, Is.True, "nothing more of the player is handled");
            Assert.That(Ended(session), Is.True);
        });
    }

    [Test]
    public void SaveRefusedOnce_SecondTryStores() {
        var test = new TestGameSession();
        GameSession session = Live(test);
        FailSaves(test, times: 1);

        Assert.That(session.MigrationSave(), Is.True);
        Assert.Multiple(() => {
            Assert.That(session.MigrationSaved, Is.True);
            Assert.That(Ended(session), Is.False);
        });
    }

    [Test]
    public void Migrate_FailedSave_NoMove() {
        var test = new TestGameSession();
        GameSession session = Closable(test);
        int mapBefore = session.Player.Value.Character.MapId;
        FailSaves(test);

        session.Migrate(Target);

        AssertEndedOffline(test, session);
        Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(mapBefore), "the last save stores the map the player is on");
    }

    // The session the failed save ends is told offline to the World (Dispose sends it for a session not in ChangeMap)
    // and stays closed: the move's finally does not set it back to its state before the move.
    private static void AssertEndedOffline(TestGameSession test, GameSession session) {
        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(Ended(session), Is.True);
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
            Assert.That(session.MigrationSaved, Is.False);
            Assert.That(test.World.PlayerUpdates.Count(update => update.CharacterId == session.CharacterId && update.Channel == -1), Is.EqualTo(1),
                "the World sets the player offline");
        });
    }

    [Test]
    public void MigrateToPlanner_FailedSave_NoMove() {
        var test = new TestGameSession();
        GameSession session = Closable(test);
        FailSaves(test);

        session.MigrateToPlanner(PlotMode.Normal);

        AssertEndedOffline(test, session);
    }

    // The second save (what beforeMove changed, after the World gave the move) does not store: the return position
    // beforeMove set is put back before the session's last save, and the map too. Asserted on the character row each
    // save writes, so on the last one (Dispose's), not on the character after the move's finally put it back.
    [Test]
    public void Migrate_SecondSaveFails_BeforeMoveUndone() {
        var test = new TestGameSession();
        GameSession session = Closable(test);
        Maple2.Model.Game.Character character = session.Player.Value.Character;
        int mapBefore = character.MapId;
        var returnBefore = new System.Numerics.Vector3(1, 2, 3);
        character.ReturnPosition = returnBefore;
        bool afterMove = false;
        var written = new List<(int MapId, System.Numerics.Vector3 Return)>();
        test.FailSave = context => {
            foreach (var row in context.ChangeTracker.Entries<Maple2.Database.Model.Character>()
                         .Where(row => row.Entity.Id == session.CharacterId)) {
                written.Add((row.Entity.MapId, new System.Numerics.Vector3(row.Entity.Profile.ReturnX, row.Entity.Profile.ReturnY, row.Entity.Profile.ReturnZ)));
            }
            return afterMove;
        };

        session.Migrate(Target, beforeMove: () => {
            character.ReturnPosition = default;
            afterMove = true;
        });

        Assert.That(written, Has.Count.GreaterThanOrEqualTo(4), "the first save, the second one's two tries, the last save");
        Assert.Multiple(() => {
            Assert.That(written[0].MapId, Is.EqualTo(Target), "the first save stores the move");
            Assert.That(written[^1].MapId, Is.EqualTo(mapBefore), "the last save stores the map the player is on");
            Assert.That(written[^1].Return, Is.EqualTo(returnBefore), "the last save stores the return position before the move");
            Assert.That(character.ReturnPosition, Is.EqualTo(returnBefore));
            Assert.That(character.MapId, Is.EqualTo(mapBefore));
        });
        // The World was asked for the move (its answer came before beforeMove); the client is not sent on.
        Assert.That(test.World.Moves, Has.Count.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(Ended(session), Is.True);
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
            Assert.That(test.World.PlayerUpdates.Count(update => update.CharacterId == session.CharacterId && update.Channel == -1), Is.EqualTo(1));
        });
    }

    // A payment beforeMove kept (a paid move's fare, GameSession.PaidFieldChange's pay) is given back by moveUndone when
    // the save after it does not store: once, and before the session's last save, which so stores the wallet with
    // the fare back and the character on the map it did not leave. Before, the fare stayed taken with no move.
    [Test]
    public void Migrate_SecondSaveFails_PaymentGivenBackBeforeTheLastSave() {
        var test = new TestGameSession();
        GameSession session = Closable(test);
        session.Currency.Meso = 10000;
        bool afterMove = false;
        int givenBack = 0;
        var written = new List<long>();
        test.FailSave = context => {
            foreach (var row in context.ChangeTracker.Entries<Maple2.Database.Model.Character>()
                         .Where(row => row.Entity.Id == session.CharacterId)) {
                written.Add(row.Entity.Currency.Meso);
            }
            return afterMove;
        };

        session.Migrate(Target, beforeMove: () => {
            Assert.That(session.Currency.TryTakeMeso(4000, notify: false), Is.True);
            afterMove = true;
        }, moveUndone: () => {
            givenBack++;
            session.Currency.ReturnMeso(4000, notify: false);
        });

        Assert.That(written, Has.Count.GreaterThanOrEqualTo(4), "the first save, the second one's two tries, the last save");
        Assert.Multiple(() => {
            Assert.That(givenBack, Is.EqualTo(1));
            Assert.That(written[^1], Is.EqualTo(10000), "the last save stores the fare given back");
            Assert.That(session.Currency.Meso, Is.EqualTo(10000));
            Assert.That(Ended(session), Is.True);
        });
    }

    // The second save's commit throws and its outcome cannot be read (no mark in memory): the move may be stored
    // whole, or nothing of it, and nothing more is stored. The session is ended only after the undo: the payment is
    // given back and the session's state put back first, so Dispose tells the World the player is offline (a session
    // in ChangeMap is one that left). Before, LockedSave cut the session first: Dispose found it in ChangeMap with the
    // target map and the fare taken, and the World was not told.
    [Test]
    public void Migrate_SecondSaveCommitUnknown_UndoneBeforeTheCut() {
        var test = new TestGameSession();
        GameSession session = Closable(test);
        int mapBefore = session.Player.Value.Character.MapId;
        int givenBack = 0;
        bool endedAtGiveBack = true;

        try {
            session.Migrate(Target, beforeMove: () => {
                Maple2.Database.Storage.DatabaseRequest<Maple2.Database.Context.Ms2Context>.CommitFault = after => {
                    if (after) {
                        Maple2.Database.Storage.DatabaseRequest<Maple2.Database.Context.Ms2Context>.CommitFault = null;
                        throw new InvalidOperationException("commit answer lost");
                    }
                };
            }, moveUndone: () => {
                givenBack++;
                endedAtGiveBack = Ended(session);
            });
        } finally {
            Maple2.Database.Storage.DatabaseRequest<Maple2.Database.Context.Ms2Context>.CommitFault = null;
        }

        Assert.Multiple(() => {
            Assert.That(givenBack, Is.EqualTo(1));
            Assert.That(endedAtGiveBack, Is.False, "given back before the cut");
            Assert.That(Ended(session), Is.True);
            Assert.That(session.Player.Value.Character.MapId, Is.EqualTo(mapBefore));
            Assert.That(session.State, Is.EqualTo(SessionState.Disconnected));
            Assert.That(test.World.PlayerUpdates.Count(update => update.CharacterId == session.CharacterId && update.Channel == -1), Is.EqualTo(1),
                "the World sets the player offline");
        });
    }

    // Tickets used by tag (the advanced air taxi ticket, ItemUseHandler.HandleCallAirTaxi) for a move to another
    // server whose second save does not store come back as the stacks they were (InventoryManager.PutBack): an
    // expiring ticket taken whole, and part of a second stack (of another id, or of the same id). Returns the session
    // after the move, the stacks used, PutBack's answer and the stored rows of the two tickets.
    private const int TicketA = 20300001, TicketB = 20300002;
    private const int Collected = 23300001, Added = 23300002, Destroyed = 23300003;

    private static (TestGameSession Test, GameSession Session, Maple2.Model.Game.Item Expiring, Maple2.Model.Game.Item Stack, long Expiry,
        List<(Maple2.Model.Game.Item Item, int Amount)>? Used, bool PutBack, List<(long Uid, int ItemId, int Amount, DateTime Expiry)> Rows) UseTicketsUndone(bool sameId) {
        var test = new TestGameSession();
        Maple2.Model.Metadata.ItemMetadata Ticket(int id) {
            Maple2.Model.Metadata.ItemMetadata metadata = TestGameSession.Metadata(id);
            return metadata with { Property = metadata.Property with { Tag = ItemTag.air_taxi_advanced } };
        }
        test.Store(TestGameSession.Metadata(2000002)); // keeps the item uids off the character id
        Maple2.Model.Game.Item expiring = test.Store(Ticket(TicketA));
        Maple2.Model.Game.Item stack = test.Store(Ticket(sameId ? TicketA : TicketB), 3);
        // The counts an add or a use makes: none is left after the stacks are put back.
        test.AddAchievement(
            TestGameSession.Trophy(Collected, ConditionType.item_collect, [100]),
            TestGameSession.Trophy(Added, ConditionType.item_add, [100]),
            TestGameSession.Trophy(Destroyed, ConditionType.item_destroy, [100]));
        GameSession session = Closable(test);
        long expiry = DateTimeOffset.UtcNow.AddDays(3).ToUnixTimeSeconds();
        session.Item.Inventory.Get(expiring.Uid)!.ExpiryTime = expiry;
        bool afterMove = false;
        List<(Maple2.Model.Game.Item Item, int Amount)>? used = null;
        GameSession.ConditionMark? destroyed = null;
        bool putBack = false;
        test.FailSave = _ => afterMove;

        // As the handler's pay and unpay.
        session.Migrate(Target, beforeMove: () => {
            destroyed = session.MarkCondition(ConditionType.item_destroy);
            used = session.Item.Inventory.ConsumeToPutBack(
                session.Item.Inventory.PlanConsume([new Maple2.Model.Game.IngredientInfo(ItemTag.air_taxi_advanced, 2)]));
            afterMove = true;
        }, moveUndone: () => {
            putBack = session.Item.Inventory.PutBack(used!);
            session.PutBackCondition(destroyed!);
            afterMove = false; // the last save stores
        });

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        var rows = context.Item.Where(row => row.OwnerId == test.CharacterId && (row.ItemId == TicketA || row.ItemId == TicketB))
            .OrderBy(row => row.Id).AsEnumerable().Select(row => (row.Id, row.ItemId, row.Amount, row.ExpiryTime)).ToList();
        Assert.That(context.Mail.Count(mail => mail.ReceiverId == test.CharacterId), Is.Zero, "nothing is mailed");
        return (test, session, expiring, stack, expiry, used, putBack, rows);
    }

    // Before, `tickets` copies of the used ticket came back as a new row (or a mail when the bag was full): another
    // id, a fresh expiry.
    [Test]
    public void Migrate_SecondSaveFails_TicketsTakenByTag_PutBackAsTheyWere() {
        var (test, session, expiring, stack, expiry, used, putBack, rows) = UseTicketsUndone(sameId: false);

        Assume.That(used?.Select(entry => (entry.Item.Uid, entry.Amount)), Is.EqualTo(new[] { (expiring.Uid, 1), (stack.Uid, 1) }));
        Assert.Multiple(() => {
            Assert.That(putBack, Is.True);
            Assert.That(Ended(session), Is.True);
            Assert.That(session.Item.Inventory.Get(expiring.Uid)?.Amount, Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Get(expiring.Uid)?.ExpiryTime, Is.EqualTo(expiry));
            Assert.That(session.Item.Inventory.Get(stack.Uid)?.Amount, Is.EqualTo(3));
            Assert.That(rows.Select(row => (row.Uid, row.ItemId, row.Amount)),
                Is.EqualTo(new[] { (expiring.Uid, TicketA, 1), (stack.Uid, TicketB, 3) }));
            Assert.That(rows[0].Expiry, Is.EqualTo(Maple2.Database.Extensions.DateTimeExtensions.FromEpochSeconds(expiry)));
        });
    }

    // One ticket stack used up whole and another of the same id in part: the whole one comes back as itself, not
    // merged into the other (its uid lost), and the put-back counts nothing (item_collect, item_add, and the
    // item_destroy of the use). Before, in the plan's order through Add, it could merge, and was counted collected.
    [Test]
    public void Migrate_SecondSaveFails_SameIdStacks_PutBackApart_WithNoCounts() {
        var (test, session, expiring, stack, _, used, putBack, rows) = UseTicketsUndone(sameId: true);

        Assume.That(used?.Select(entry => (entry.Item.Uid, entry.Amount)), Is.EqualTo(new[] { (expiring.Uid, 1), (stack.Uid, 1) }));
        Assert.Multiple(() => {
            Assert.That(putBack, Is.True);
            Assert.That(session.Item.Inventory.Get(expiring.Uid)?.Amount, Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Get(stack.Uid)?.Amount, Is.EqualTo(3));
            Assert.That(rows.Select(row => (row.Uid, row.Amount)), Is.EqualTo(new[] { (expiring.Uid, 1), (stack.Uid, 3) }));
            Assert.That(test.TrophyCounter(Collected) ?? 0, Is.Zero, "item_collect");
            Assert.That(test.TrophyCounter(Added) ?? 0, Is.Zero, "item_add");
            Assert.That(test.TrophyCounter(Destroyed) ?? 0, Is.Zero, "item_destroy");
        });
    }

    // The merets-spent count (use_merat) a meret air taxi's pay made is put back when the move to another server is
    // undone after it (TaxiHandler: MarkCondition before NotifyMeretTaken, PutBackCondition on unpay): the merets came
    // back and the count stayed. A trophy the count took to a grade keeps it.
    [Test]
    public void Migrate_SecondSaveFails_MeretsSpentCountPutBack() {
        const int Counting = 23200041, Begun = 23200042, Reached = 23200043;
        var test = new TestGameSession();
        test.AddAchievement(
            TestGameSession.Trophy(Counting, ConditionType.use_merat, [100000]),
            TestGameSession.Trophy(Reached, ConditionType.use_merat, [550, 100000]));
        GameSession session = Closable(test);
        Maple2.Model.Game.Quest quest = test.StartQuest(TestGameSession.QuestData(91000001) with {
            Conditions = [new Maple2.Model.Metadata.ConditionMetadata(ConditionType.use_merat, 100000, null, null)],
        });
        session.Currency.ReportMeretSpent(-100);
        // Begun by the pay's count (a trophy the player had no row of).
        test.AddAchievement(TestGameSession.Trophy(Begun, ConditionType.use_merat, [100000]));
        bool afterMove = false;
        GameSession.ConditionMark? spent = null;
        test.FailSave = _ => afterMove;

        session.Migrate(Target, beforeMove: () => {
            spent = session.MarkCondition(ConditionType.use_merat);
            session.Currency.ReportMeretSpent(-500);
            afterMove = true;
        }, moveUndone: () => session.PutBackCondition(spent!));

        Assert.Multiple(() => {
            Assert.That(Ended(session), Is.True);
            Assert.That(test.TrophyCounter(Counting), Is.EqualTo(100));
            Assert.That(test.TrophyCounter(Begun), Is.EqualTo(0));
            Assert.That(test.TrophyCounter(Reached), Is.EqualTo(600), "the grade reached stays, with its counter");
            Assert.That(quest.Conditions[0].Counter, Is.EqualTo(100), "the quest's condition");
        });
    }

    // A move that went keeps the payment: moveUndone does not run.
    [Test]
    public void Migrate_PaidMoveThatWent_KeepsThePayment() {
        var test = new TestGameSession();
        GameSession session = Closable(test);
        int givenBack = 0;

        session.Migrate(Target, beforeMove: () => { }, moveUndone: () => givenBack++);

        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Has.Count.EqualTo(1));
            Assert.That(givenBack, Is.Zero);
        });
    }

    [Test]
    public void Migrate_SaveRefusedOnce_Moves() {
        var test = new TestGameSession();
        GameSession session = Live(test);
        FailSaves(test, times: 1);

        session.Migrate(Target);

        Assert.That(test.World.Moves, Has.Count.EqualTo(1));
    }

    [Test]
    public void ChannelChange_FailedSave_NoMove() {
        var test = new TestGameSession();
        GameSession session = Live(test);
        FailSaves(test);

        new ChannelHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => writer.WriteShort(1)));

        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(session.State, Is.EqualTo(SessionState.Connected));
        });
    }

    [Test]
    public void QuitToCharacterList_FailedSave_NoMove() {
        var test = new TestGameSession();
        GameSession session = Live(test);
        Maple2.Model.Game.Character character = session.Player.Value.Character;
        int mapBefore = character.MapId;
        character.ReturnMaps.Push(Target);
        FailSaves(test);

        new QuitHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => writer.WriteBool(false)));

        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(Ends(session), Is.True);
            Assert.That(character.MapId, Is.EqualTo(mapBefore), "the return map the quit set is put back");
        });
    }

    // A quit the World refuses after the save stored puts the return map back too: the session's last save stores
    // the map the character is on.
    [Test]
    public void QuitToCharacterList_WorldRefuses_MapPutBack() {
        var test = new TestGameSession();
        GameSession session = Live(test);
        Maple2.Model.Game.Character character = session.Player.Value.Character;
        int mapBefore = character.MapId;
        character.ReturnMaps.Push(Target);
        test.World.MoveError = new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "gone"));

        new QuitHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => writer.WriteBool(false)));

        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Has.Count.EqualTo(1), "the save stored and the World was asked");
            Assert.That(character.MapId, Is.EqualTo(mapBefore), "the return map the quit set is put back");
        });
    }
}
