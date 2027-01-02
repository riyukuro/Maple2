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
using Maple2.Tools;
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

    // The game event table of a real data pack. The client's item data has the `items` that are held, with the rank the item
    // ingest gives them (1, and none for the global client, whose data pack names no rank), and lacks the others.
    private static GameEventTable IngestTable(out string locale, params (int Id, bool Held)[] items) {
        locale = string.Empty;
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root)
            || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))
            || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d and Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        string? played = ClientPriceConstants.PackOption(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML"));
        using var serverReader = new M2dReader(Path.Combine(root!, "Server.m2d"));
        using var clientReader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using M2dReader? playedReader = played is { } playedPath && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Filter.Load(clientReader, locale, env);
        FeatureLevels.Apply();

        // The item ingest runs before this one and holds the client's items.
        Dictionary<int, ItemFacts> facts = ItemMapper.ItemFactsById;
        (int Item, ItemFacts? Before)[] before = items.Select(item => (item.Id, facts.TryGetValue(item.Id, out ItemFacts fact) ? fact : (ItemFacts?) null)).ToArray();
        foreach ((int id, bool held) in items) {
            if (held) {
                facts[id] = ItemFacts.Of(ClientItem(id));
            } else {
                facts.Remove(id);
            }
        }
        var mapper = new ServerTableMapper(serverReader, clientReader, playedReader);
        try {
            return (GameEventTable) typeof(ServerTableMapper).GetMethod("ParseGameEventTable", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(mapper, null)!;
        } finally {
            foreach ((int item, ItemFacts? fact) in before) {
                if (fact is { } known) {
                    facts[item] = known;
                } else {
                    facts.Remove(item);
                }
            }
        }
    }

    private static ItemMetadata ClientItem(int id) {
        ItemMetadata item = TestGameSession.Metadata(id);
        return item with { Property = item.Property with { Rank = ClientVersion.IsGms2 ? 0 : 1 } };
    }

    // Real data-pack ingest: the table has a running board, and on KR it is 270005 with the retail packet's rewards.
    // Skips when MS2_DATA_FOLDER is not set.
    [Test]
    public void Ingest_RunsABoard() {
        GameEventTable table = IngestTable(out string locale);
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

    private const int Ticket = 30001179;
    private const int LoginMail = 120153;
    private const int PlayTime = 160101;

    private static DailyLoginReward TwoADay(int ticket = Ticket) => new(200926008, [new RewardItem(ticket, 1, 2)]);

    private static DTReward OneOneTwo(int ticket = Ticket) => new([
        new DTReward.Entry(0, 1200, 200926009, new RewardItem(ticket, 1, 1)),
        new DTReward.Entry(0, 1200, 200926010, new RewardItem(ticket, 1, 1)),
        new DTReward.Entry(0, 1200, 200926011, new RewardItem(ticket, 1, 2)),
    ]);

    // The rows that ran beside WithRounds and gave its ticket, a later login mail with the ticket, and one of the
    // board's days with another item.
    private static readonly GameEventMetadata Login = Row(LoginMail, TwoADay(), WithRounds.StartTime.AddHours(1), WithRounds.EndTime.AddHours(1), GameEventType.DailyLoginReward);
    private static readonly GameEventMetadata Play = Row(PlayTime, OneOneTwo(), WithRounds.StartTime.AddHours(1), WithRounds.EndTime.AddHours(1), GameEventType.DTReward);
    private static readonly GameEventMetadata LaterLogin = Row(120143, TwoADay(), WithRounds.EndTime.AddDays(60), WithRounds.EndTime.AddDays(90), GameEventType.DailyLoginReward);
    private static readonly GameEventMetadata OtherItem = Row(120100, TwoADay(20000001), WithRounds.StartTime, WithRounds.EndTime, GameEventType.DailyLoginReward);
    private static readonly GameEventMetadata[] AllEnded = [Plain, WithRounds, Login, Play, LaterLogin, OtherItem];

    private static List<GameEventMetadata> Companions(IEnumerable<GameEventMetadata> running, Func<int, int>? clientRank = null) {
        GameEventMetadata board = DefaultMapleopolyBoard.Rows(AllEnded, Now, new HashSet<int>()).Single();
        Dictionary<int, GameEventMetadata> table = running.Append(board).ToDictionary(row => row.Id);
        return DefaultMapleopolyBoard.Companions(board, AllEnded, table, clientRank ?? (_ => 1));
    }

    // The default board's ticket: the login mail and the play-time row of the board's own days run as long as it does,
    // with their own amounts and mails.
    [Test]
    public void Companions_RunAsLongAsTheBoard() {
        GameEventMetadata board = DefaultMapleopolyBoard.Rows(AllEnded, Now, new HashSet<int>()).Single();
        List<GameEventMetadata> rows = Companions([]);
        Assert.Multiple(() => {
            Assert.That(rows.Select(row => row.Id), Is.EquivalentTo(new[] { LoginMail, PlayTime }));
            Assert.That(rows.Select(row => (row.StartTime, row.EndTime)), Has.All.EqualTo((board.StartTime, board.EndTime)));
            Assert.That(rows.Single(row => row.Id == LoginMail).Data, Is.EqualTo(Login.Data));
            Assert.That(rows.Single(row => row.Id == PlayTime).Data, Is.EqualTo(Play.Data));
        });
    }

    // A row of the data that gives the ticket now is not doubled; one of the other type still runs.
    [Test]
    public void Companions_ARunningRowIsNotDoubled() {
        GameEventMetadata live = Row(120200, TwoADay(), Now.AddDays(-2), Now.AddDays(10), GameEventType.DailyLoginReward);
        GameEventMetadata replayed = Login with { StartTime = Now.AddDays(-2), EndTime = Now.AddDays(10) };
        GameEventMetadata otherItem = live with { Data = TwoADay(20000001) };
        Assert.Multiple(() => {
            Assert.That(Companions([live]).Select(row => row.Id), Is.EqualTo(new[] { PlayTime }));
            Assert.That(Companions([replayed]).Select(row => row.Id), Is.EqualTo(new[] { PlayTime }));
            Assert.That(Companions([otherItem]).Select(row => row.Id), Is.EquivalentTo(new[] { LoginMail, PlayTime }));
        });
    }

    // A row still to come that gives the ticket: the companion of its type ends where it starts.
    [Test]
    public void Companions_EndWhereAComingRowStarts() {
        GameEventMetadata coming = Row(120200, TwoADay(), Now.AddDays(5), Now.AddDays(10), GameEventType.DailyLoginReward);
        List<GameEventMetadata> rows = Companions([coming]);
        Assert.That(rows.Single(row => row.Id == LoginMail).EndTime, Is.EqualTo(coming.StartTime));
        Assert.That(rows.Single(row => row.Id == PlayTime).EndTime, Is.GreaterThan(Now.AddYears(10)));
    }

    // A ticket the client's item data lacks is not mailed.
    [Test]
    public void Companions_ItemTheClientLacks_None() {
        Assert.That(Companions([], item => item == Ticket ? 0 : 1), Is.Empty);
    }

    // The rows kept for a GM start: by ended board, at their own dates, without the boards that had none.
    [Test]
    public void ByBoard_KeepsTheRowsOfEachBoard() {
        Dictionary<int, GameEventMetadata[]> byBoard = DefaultMapleopolyBoard.ByBoard([Plain, WithRounds], AllEnded, new Dictionary<int, GameEventMetadata>(), _ => 1);
        Assert.That(byBoard.Keys, Is.EqualTo(new[] { WithRounds.Id }));
        Assert.That(byBoard[WithRounds.Id], Is.EquivalentTo(new[] { Login, Play }));
    }

    // Both locales' data name the same two rows beside 270005: 2 tickets a day by the login mail, and 1, 1 and 2 for
    // each further 20 minutes of play. Skips when MS2_DATA_FOLDER is not set.
    [Test]
    public void Ingest_TheBoardsTicketComesWithIt() {
        GameEventTable table = IngestTable(out string locale, items: (Ticket, true));
        if (locale is not ("KR" or "NA")) {
            Assert.Ignore($"{locale} runs another board");
        }
        GameEventMetadata board = table.Entries.Values.Single(gameEvent => gameEvent.Type == GameEventType.BlueMarble);
        List<GameEventMetadata> givers = table.Entries.Values
            .Where(row => MapleopolyStartRules.GivenItems(row.Data).Contains(((BlueMarble) board.Data).RequiredItem.ItemId)).ToList();
        Assert.That(givers.Select(row => row.Id), Is.EquivalentTo(new[] { LoginMail, PlayTime }));
        var login = (DailyLoginReward) table.Entries[LoginMail].Data;
        var play = (DTReward) table.Entries[PlayTime].Data;
        Assert.Multiple(() => {
            Assert.That(((BlueMarble) board.Data).RequiredItem.ItemId, Is.EqualTo(Ticket));
            Assert.That(givers.Select(row => (row.StartTime, row.EndTime)), Has.All.EqualTo((board.StartTime, board.EndTime)));
            Assert.That((login.MailId, login.MinLevel), Is.EqualTo((200926008, 0)));
            Assert.That(login.Items, Is.EqualTo(new[] { new RewardItem(Ticket, 1, 2) }));
            Assert.That(play.Entries.Select(entry => (entry.StartDuration, entry.EndDuration, entry.MailContentId, entry.Item)), Is.EqualTo(new[] {
                (0, 1200, 200926009, new RewardItem(Ticket, 1, 1)),
                (0, 1200, 200926010, new RewardItem(Ticket, 1, 1)),
                (0, 1200, 200926011, new RewardItem(Ticket, 1, 2)),
            }));
            Assert.That(table.BoardCompanions?.ContainsKey(board.Id) ?? false, Is.False);
        });
    }

    // The same data without the ticket in the client's item data: the board runs, and nothing gives a ticket the client
    // can not show. Skips when MS2_DATA_FOLDER is not set.
    [Test]
    public void Ingest_NoTicketTheClientLacks() {
        GameEventTable table = IngestTable(out _, items: (Ticket, false));
        Assert.Multiple(() => {
            Assert.That(table.Entries.Values.Count(gameEvent => gameEvent.Type == GameEventType.BlueMarble), Is.EqualTo(1));
            Assert.That(table.Entries.Keys, Has.None.EqualTo(LoginMail).And.None.EqualTo(PlayTime));
        });
    }
}
