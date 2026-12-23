using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// The GM start of an ended Mapleopoly board: with no live board the client's Mapleopoly requests (load 0, roll 1,
// result 3) get only its cannot-roll error (5); the ingest keeps the ended board rows apart (EndedBoards) and
// "mapleopoly start" runs one on the channel, after which the load answers with the board.
public class MapleopolyStartTests {
    private const int OldBoard = 101;
    private const int RoundsBoard = 102;
    private const int LateBoard = 103;
    private static readonly DateTime Ended = new(2020, 3, 1, 10, 0, 0);

    private static GameEventMetadata Row(int id, GameEventType type, GameEventData data, DateTime start, DateTime end) =>
        new(id, type, start, end, TimeSpan.Zero, TimeSpan.Zero, [], data, string.Empty, string.Empty, string.Empty, string.Empty);

    private static BlueMarble Board(int rounds) => new(new ItemComponent(1, 1, 1, ItemTag.None),
        Enumerable.Range(1, rounds).Select(round => new BlueMarble.Round(round, new ItemComponent(2, 1, 1, ItemTag.None))).ToArray(),
        [new BlueMarble.Slot(BlueMarbleSlotType.Start, 0, new ItemComponent(0, 0, 0, ItemTag.None)),
            new BlueMarble.Slot(BlueMarbleSlotType.Item, 0, new ItemComponent(3, 1, 1, ItemTag.None))]);

    // The ended rows: an old board without rounds that ended last, a board with rounds, a row of another type.
    private static List<GameEventMetadata> EndedRows() => [
        Row(OldBoard, GameEventType.BlueMarble, Board(0), Ended.AddDays(-30), Ended.AddDays(10)),
        Row(RoundsBoard, GameEventType.BlueMarble, Board(2), Ended.AddDays(-14), Ended),
        Row(LateBoard, GameEventType.SaleChat, new SaleChat(1, 1), Ended.AddDays(-1), Ended.AddDays(20)),
    ];

    [Test]
    public void Rules_KeepOnlyTheBoards() {
        Assert.That(MapleopolyStartRules.Kept(EndedRows()).Keys, Is.EquivalentTo(new[] { OldBoard, RoundsBoard }));
    }

    // A board the ingest replayed is in the events under its own id, so it is not kept for the start.
    [Test]
    public void Rules_LeaveOutTheRunningBoards() {
        Assert.That(MapleopolyStartRules.Kept(EndedRows(), id => id == RoundsBoard).Keys, Is.EquivalentTo(new[] { OldBoard }));
    }

    [Test]
    public void Rules_PickTheNamedBoardOrTheLastWithRounds() {
        Dictionary<int, GameEventMetadata> boards = MapleopolyStartRules.Kept(EndedRows());
        Assert.Multiple(() => {
            Assert.That(MapleopolyStartRules.Pick(boards, 0, out _)?.Id, Is.EqualTo(RoundsBoard));
            Assert.That(MapleopolyStartRules.Pick(boards, OldBoard, out _)?.Id, Is.EqualTo(OldBoard));
            Assert.That(MapleopolyStartRules.Pick(boards, LateBoard, out string missing), Is.Null);
            Assert.That(missing, Does.Contain($"{OldBoard}, {RoundsBoard}"));
            Assert.That(MapleopolyStartRules.Pick(null, 0, out string none), Is.Null);
            Assert.That(none, Is.Not.Empty);
        });
    }

    [Test]
    public void Rules_MovedKeepsTheLength() {
        GameEventMetadata board = EndedRows()[1];
        DateTime now = new(2026, 12, 6, 12, 30, 0);
        GameEventMetadata moved = MapleopolyStartRules.Moved(board, now);
        Assert.That((moved.StartTime, moved.EndTime - moved.StartTime, moved.Data), Is.EqualTo((now, board.EndTime - board.StartTime, board.Data)));
    }

    private static TestGameSession Test(IReadOnlyDictionary<int, GameEventMetadata>? boards) {
        var test = new TestGameSession();
        test.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()) { EndedBoards = boards });
        test.Start();
        return test;
    }

    private static List<byte[]> Load(TestGameSession test) {
        test.TakeSent();
        new MapleopolyHandler { ItemMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => writer.WriteByte(0)));
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Mapleopoly).ToList();
    }

    // No ended board in the table (one ingested before): nothing starts and the load still gets the error.
    [Test]
    public void Command_NoBoard_StartsNothing() {
        TestGameSession test = Test(null);
        Assert.That(MapleopolyCommand.Start(test.Session, 0, DateTime.Now, out string message), Is.False, message);
        Assert.That(Load(test).Single(), Is.EqualTo(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_dice_not_complete).ToArray()));
    }

    // The start runs the board with rounds from now on: the load answers with its tiles and ticket; a second start
    // is refused while it runs.
    [Test]
    public void Command_StartsTheBoard_LoadAnswers() {
        TestGameSession test = Test(MapleopolyStartRules.Kept(EndedRows()));
        GameSession session = test.Session;
        Assert.That(Load(test).Single(), Is.EqualTo(MapleopolyPacket.Error(MapleopolyError.s_bluemarble_result_dice_not_complete).ToArray()));

        Assert.That(MapleopolyCommand.Start(session, 0, DateTime.Now, out string message), Is.True, message);
        GameEvent live = session.FindEvent(GameEventType.BlueMarble).Single();
        var board = (BlueMarble) live.Metadata.Data;
        Assert.Multiple(() => {
            Assert.That(live.Id, Is.EqualTo(RoundsBoard));
            Assert.That(Load(test).Single(), Is.EqualTo(MapleopolyPacket.Load(board.Slots, board.RequiredItem.ItemId, 0, 0, board.RequiredItem.Amount).ToArray()));
            Assert.That(MapleopolyCommand.Start(session, OldBoard, DateTime.Now, out string refused), Is.False);
            Assert.That(refused, Does.Contain($"{RoundsBoard}"));
        });
    }

    // A start whose run has ended is still held by the channel; the next start replaces it.
    [Test]
    public void Command_StartAgainAfterTheRunEnded() {
        TestGameSession test = Test(MapleopolyStartRules.Kept(EndedRows()));
        GameEventMetadata board = EndedRows()[1];
        DateTime past = DateTime.Now - (board.EndTime - board.StartTime) - TimeSpan.FromDays(1);
        Assert.That(MapleopolyCommand.Start(test.Session, RoundsBoard, past, out string first), Is.True, first);
        Assert.That(test.Session.FindEvent(GameEventType.BlueMarble), Is.Empty);

        Assert.That(MapleopolyCommand.Start(test.Session, RoundsBoard, DateTime.Now, out string second), Is.True, second);
        Assert.That(test.Session.FindEvent(GameEventType.BlueMarble).Single().Id, Is.EqualTo(RoundsBoard));
    }

    // The ingest's default board (RoundsBoard, running for years) lets a named GM start take its place on the channel.
    private static TestGameSession TestWithDefaultBoard(int defaultBoardId) {
        var test = new TestGameSession();
        test.SetServerTable(new GameEventTable(new Dictionary<int, GameEventMetadata>()) {
            EndedBoards = MapleopolyStartRules.Kept(EndedRows(), id => id == RoundsBoard),
            DefaultBoardId = defaultBoardId,
        });
        test.Start();
        GameEventMetadata board = EndedRows()[1];
        test.Session.AddEvent(new GameEvent(board with { StartTime = DateTime.Now.AddDays(-1), EndTime = DateTime.Now.AddYears(20) }));
        Assert.That(test.Session.FindEvent(GameEventType.BlueMarble).Single().Id, Is.EqualTo(RoundsBoard));
        return test;
    }

    [Test]
    public void Command_NamedBoardReplacesTheDefaultBoard() {
        TestGameSession test = TestWithDefaultBoard(RoundsBoard);
        Assert.That(MapleopolyCommand.Start(test.Session, OldBoard, DateTime.Now, out string message), Is.True, message);
        Assert.That(test.Session.FindEvent(GameEventType.BlueMarble).Single().Id, Is.EqualTo(OldBoard));
    }

    // No id would pick the board the default already is: the default stays.
    [Test]
    public void Command_NoIdKeepsTheDefaultBoard() {
        TestGameSession test = TestWithDefaultBoard(RoundsBoard);
        Assert.That(MapleopolyCommand.Start(test.Session, 0, DateTime.Now, out string message), Is.False);
        Assert.That(message, Does.Contain($"{RoundsBoard}"));
        Assert.That(test.Session.FindEvent(GameEventType.BlueMarble).Single().Id, Is.EqualTo(RoundsBoard));
    }

    // A board the data itself runs (no default id in the table) is never replaced.
    [Test]
    public void Command_ABoardOfTheDataIsNotReplaced() {
        TestGameSession test = TestWithDefaultBoard(0);
        Assert.That(MapleopolyCommand.Start(test.Session, OldBoard, DateTime.Now, out string message), Is.False);
        Assert.That(message, Does.Contain($"{RoundsBoard}"));
        Assert.That(test.Session.FindEvent(GameEventType.BlueMarble).Single().Id, Is.EqualTo(RoundsBoard));
    }

    private const int LoginMail = 111;
    private const int PlayTime = 112;

    // The rows that gave the boards' ticket (item 1) while the board with rounds ran.
    private static GameEventMetadata[] TicketRows() => [
        Row(LoginMail, GameEventType.DailyLoginReward, new DailyLoginReward(5, [new RewardItem(1, 1, 2)]), Ended.AddDays(-14), Ended),
        Row(PlayTime, GameEventType.DTReward, new DTReward([new DTReward.Entry(0, 1200, 6, new RewardItem(1, 1, 1))]), Ended.AddDays(-14), Ended),
    ];

    private static TestGameSession TestWithTickets(params GameEventMetadata[] entries) {
        var test = new TestGameSession();
        test.SetServerTable(new GameEventTable(entries.ToDictionary(row => row.Id)) {
            EndedBoards = MapleopolyStartRules.Kept(EndedRows()),
            BoardCompanions = new Dictionary<int, GameEventMetadata[]> { [RoundsBoard] = TicketRows() },
        });
        test.Start();
        return test;
    }

    private static int[] TicketEvents(TestGameSession test) => test.Session.FindEvent(GameEventType.DailyLoginReward)
        .Concat(test.Session.FindEvent(GameEventType.DTReward)).Select(gameEvent => gameEvent.Id).ToArray();

    // The rows that gave the board's ticket start and end with it.
    [Test]
    public void Command_StartsTheTicketRowsWithTheBoard() {
        TestGameSession test = TestWithTickets();
        Assert.That(MapleopolyCommand.Start(test.Session, 0, DateTime.Now, out string message), Is.True, message);
        GameEvent board = test.Session.FindEvent(GameEventType.BlueMarble).Single();
        Assert.Multiple(() => {
            Assert.That(message, Does.Contain($"{LoginMail}, {PlayTime}"));
            Assert.That(TicketEvents(test), Is.EqualTo(new[] { LoginMail, PlayTime }));
            Assert.That(test.Session.Events.Where(row => row.Id is LoginMail or PlayTime).Select(row => (row.StartTime, row.EndTime)),
                Has.All.EqualTo((board.StartTime, board.EndTime)));
        });
    }

    // A board that had no such rows starts alone.
    [Test]
    public void Command_ABoardWithoutTicketRowsStartsAlone() {
        TestGameSession test = TestWithTickets();
        Assert.That(MapleopolyCommand.Start(test.Session, OldBoard, DateTime.Now, out string message), Is.True, message);
        Assert.That(TicketEvents(test), Is.Empty);
    }

    // An event of the channel that gives the ticket already is not doubled; the other type starts.
    [Test]
    public void Command_ARunningTicketRowIsNotDoubled() {
        TestGameSession test = TestWithTickets();
        GameEventMetadata live = TicketRows()[0] with { Id = 120, StartTime = DateTime.Now.AddDays(-1), EndTime = DateTime.Now.AddDays(90) };
        test.Session.AddEvent(new GameEvent(live));
        Assert.That(MapleopolyCommand.Start(test.Session, 0, DateTime.Now, out string message), Is.True, message);
        Assert.That(TicketEvents(test), Is.EqualTo(new[] { 120, PlayTime }));
    }

    // A row of the data that is still to come ends the started one of its type at its start.
    [Test]
    public void Command_AComingTicketRowEndsTheStartedOne() {
        GameEventMetadata coming = TicketRows()[0] with { Id = 120, StartTime = DateTime.Now.AddDays(3), EndTime = DateTime.Now.AddDays(30) };
        TestGameSession test = TestWithTickets(coming);
        Assert.That(MapleopolyCommand.Start(test.Session, 0, DateTime.Now, out string message), Is.True, message);
        Assert.That(test.Session.FindEvent(GameEventType.DailyLoginReward).Single().Metadata.EndTime, Is.EqualTo(coming.StartTime));
    }

    // The rows of a start whose run has ended are still held by the channel; the next start replaces them.
    [Test]
    public void Command_StartAgain_ReplacesTheTicketRows() {
        TestGameSession test = TestWithTickets();
        GameEventMetadata board = EndedRows()[1];
        DateTime past = DateTime.Now - (board.EndTime - board.StartTime) - TimeSpan.FromDays(1);
        Assert.That(MapleopolyCommand.Start(test.Session, RoundsBoard, past, out string first), Is.True, first);
        Assert.That(TicketEvents(test), Is.Empty);
        Assert.That(MapleopolyCommand.Start(test.Session, RoundsBoard, DateTime.Now, out string second), Is.True, second);
        Assert.That(TicketEvents(test), Is.EqualTo(new[] { LoginMail, PlayTime }));
    }
}
