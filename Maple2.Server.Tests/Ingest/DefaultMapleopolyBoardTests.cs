using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using M2dXmlGenerator;
using NUnit.Framework;

namespace Maple2.Server.Tests.Ingest;

// The Mapleopoly board out of the box: when no board row runs or is to come, the board the GM start would pick runs
// from the ingest day on.
public class DefaultMapleopolyBoardTests {
    private static readonly DateTime Now = new(2026, 12, 12, 19, 30, 0);

    private static BlueMarble Board(int rounds) => new(new ItemComponent(30001179, -1, 1, ItemTag.None),
        Enumerable.Range(1, rounds).Select(round => new BlueMarble.Round(round * 5, new ItemComponent(2, 1, 1, ItemTag.None))).ToArray(),
        [new BlueMarble.Slot(BlueMarbleSlotType.Start, 0, new ItemComponent(0, 0, 0, ItemTag.None)),
            new BlueMarble.Slot(BlueMarbleSlotType.Item, 0, new ItemComponent(3, 1, 1, ItemTag.None))]);

    private static GameEventMetadata Row(int id, GameEventData data, DateTime start, DateTime end, GameEventType type = GameEventType.BlueMarble) =>
        new(id, type, start, end, TimeSpan.Zero, TimeSpan.Zero, [], data, string.Empty, string.Empty, string.Empty, string.Empty);

    private static readonly GameEventMetadata Plain = Row(270004, Board(0), new DateTime(2018, 9, 6, 7, 0, 0), new DateTime(2018, 10, 4, 7, 0, 0));
    private static readonly GameEventMetadata WithRounds = Row(270005, Board(3), new DateTime(2019, 1, 10, 7, 0, 0), new DateTime(2019, 2, 7, 7, 0, 0));

    // No board runs: the board with rounds that ended last runs from the ingest day on, open-ended, with its own
    // id and data; a later ingest makes the same row.
    [Test]
    public void NoLiveBoard_TheLastBoardWithRoundsRuns() {
        List<GameEventMetadata> rows = DefaultMapleopolyBoard.Rows([Plain, WithRounds], Now, new HashSet<int>());
        GameEventMetadata board = rows.Single();
        Assert.Multiple(() => {
            Assert.That(board.Id, Is.EqualTo(WithRounds.Id));
            Assert.That(board.Data, Is.EqualTo(WithRounds.Data));
            Assert.That(board.StartTime, Is.EqualTo(new DateTime(2026, 12, 12)));
            Assert.That(board.EndTime, Is.EqualTo(board.StartTime + DefaultMapleopolyBoard.Horizon));
            Assert.That(board.StartTime.Kind, Is.EqualTo(DateTimeKind.Unspecified));
            Assert.That(DefaultMapleopolyBoard.Rows([WithRounds, Plain], Now.AddHours(3), new HashSet<int>()).Single(), Is.EqualTo(board));
            // The next day's ingest moves the start to that day.
            Assert.That(DefaultMapleopolyBoard.Rows([Plain, WithRounds], Now.AddDays(1), new HashSet<int>()).Single().StartTime,
                Is.EqualTo(new DateTime(2026, 12, 13)));
        });
    }

    // A board row that runs or is still to come is the board: nothing is added. Other ended events do not matter.
    [Test]
    public void LiveOrComingBoard_NoneAdded() {
        GameEventMetadata live = Row(270010, Board(3), Now.AddDays(-3), Now.AddDays(20));
        GameEventMetadata coming = Row(270011, Board(3), Now.AddDays(5), Now.AddDays(30));
        Assert.Multiple(() => {
            Assert.That(DefaultMapleopolyBoard.Rows([WithRounds, live], Now, new HashSet<int>()), Is.Empty);
            Assert.That(DefaultMapleopolyBoard.Rows([WithRounds, coming], Now, new HashSet<int>()), Is.Empty);
        });
    }

    // No board row at all, or a board row whose id the data already runs under another row: none.
    [Test]
    public void NoBoardRowOrTakenId_None() {
        GameEventMetadata other = Row(5, new StringBoardLink("x"), new DateTime(2019, 1, 1), new DateTime(2019, 2, 1), GameEventType.StringBoardLink);
        Assert.Multiple(() => {
            Assert.That(DefaultMapleopolyBoard.Rows([], Now, new HashSet<int>()), Is.Empty);
            Assert.That(DefaultMapleopolyBoard.Rows([other], Now, new HashSet<int>()), Is.Empty);
            Assert.That(DefaultMapleopolyBoard.Rows([Plain, WithRounds], Now, new HashSet<int> { WithRounds.Id }), Is.Empty);
        });
    }

    // The server runs the added board: with only the ended rows a channel has no board and the dialog's load gets the
    // client's cannot-roll error; with the default row it answers with the board's tiles and dice.
    [Test]
    public void AddedRow_TheLoadAnswersWithTheBoard() {
        byte[] error = MapleopolyPacket.Error(Maple2.Model.Error.MapleopolyError.s_bluemarble_result_dice_not_complete).ToArray();
        byte[] Load(TestGameSession test) {
            test.TakeSent();
            new MapleopolyHandler { ItemMetadata = null! }.Handle(test.Session, TestGameSession.Packet(writer => writer.WriteByte(0)));
            return test.TakeSent().Where(packet => TestGameSession.Op(packet) == Maple2.Server.Core.Constants.SendOp.Mapleopoly).Single();
        }

        var bare = new TestGameSession();
        bare.AddEvent(WithRounds.Id, WithRounds.Type, WithRounds.Data, WithRounds.StartTime, WithRounds.EndTime);
        bare.Start();
        Assert.That(Load(bare), Is.EqualTo(error));

        GameEventMetadata row = DefaultMapleopolyBoard.Rows([WithRounds], DateTime.Now, new HashSet<int>()).Single();
        var test = new TestGameSession();
        test.AddEvent(row.Id, row.Type, row.Data, row.StartTime, row.EndTime);
        test.Start();
        var board = (BlueMarble) row.Data;
        Assert.That(Load(test), Is.EqualTo(MapleopolyPacket.Load(board.Slots, board.RequiredItem.ItemId, 0, 0, board.RequiredItem.Amount).ToArray()));
    }

    // The retail GameEvent packet (build 2500) names board 270005 with 14 lap rewards: round, item, rank, count.
    private static readonly (int Round, int Item, int Count)[] Retail = [
        (0, 40100054, 5), (1, 20302686, 1), (2, 20303285, 1), (3, 20303286, 1), (5, 20303095, 10), (10, 20303227, 1),
        (15, 40100050, 2000), (20, 20001752, 10), (25, 20303226, 1), (30, 20303212, 5), (35, 20303226, 1),
        (40, 40100050, 3000), (45, 40100051, 200), (50, 20303227, 2)];

    // Real data-pack ingest: the table has a running board, and on KR it is 270005 with the retail packet's rewards.
    // Skips when MS2_DATA_FOLDER is not set.
    [Test]
    public void Ingest_RunsABoard() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root)
            || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))
            || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d and Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        string? played = ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
        using var serverReader = new M2dReader(Path.Combine(root!, "Server.m2d"));
        using var clientReader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? playedReader = played is { } playedPath && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Filter.Load(clientReader, locale, env);
        FeatureLevels.Apply();

        var mapper = new ServerTableMapper(serverReader, clientReader, playedReader);
        var table = (GameEventTable) typeof(ServerTableMapper).GetMethod("ParseGameEventTable", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(mapper, null)!;
        GameEventMetadata board = table.Entries.Values.Single(gameEvent => gameEvent.Type == GameEventType.BlueMarble);
        var data = (BlueMarble) board.Data;
        Assert.Multiple(() => {
            Assert.That(board.StartTime, Is.LessThanOrEqualTo(DateTime.Now));
            Assert.That(board.EndTime, Is.GreaterThan(DateTime.Now.AddYears(10)));
            Assert.That(data.Slots, Is.Not.Empty);
            Assert.That(table.EndedBoards?.ContainsKey(board.Id) ?? false, Is.False);
            Assert.That(table.DefaultBoardId, Is.EqualTo(board.Id));
            // Retail sends rank 1 for every lap reward (the rows name no grade), items of rank 3 and 4 included.
            var lapRewards = data.Rounds.Select(round => GameEvent.RarityByte(round.Item.Rarity)).ToArray();
            Assert.That(lapRewards, Has.Length.EqualTo(14));
            Assert.That(lapRewards, Has.All.EqualTo((byte) 1));
            if (locale == "KR") {
                Assert.That(board.Id, Is.EqualTo(270005));
                Assert.That(data.Rounds.Select(round => (round.RoundCount, round.Item.ItemId, round.Item.Amount)), Is.EqualTo(Retail));
            }
        });
    }
}
