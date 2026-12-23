using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Xml;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace Maple2.Server.Tests.Game.Manager;

// A room's score bonus (dungeonroom.xml scoreBonusId, table/Server/DungeonScoreBonus.xml): a counted clear adds the
// mesos of every step the board's score reached.
public class DungeonScoreBonusTests {
    private const int Room = 29001001;

    private const string Table = """
        <ms2>
          <scoreBonus bonusId="1" requireScore="600" itemId="0" count="20000" />
          <scoreBonus bonusId="1" requireScore="100" itemId="0" count="7500" />
          <scoreBonus bonusId="1" requireScore="1100" itemId="0" count="4500" />
          <scoreBonus bonusId="2" requireScore="30000" itemId="0" count="100000" />
        </ms2>
        """;

    private static DungeonScoreBonusTable Map() {
        var document = new XmlDocument();
        document.LoadXml(Table);
        return ServerTableMapper.MapDungeonScoreBonus(document);
    }

    [Test]
    public void Map_GroupsTheStepsByBonus() {
        DungeonScoreBonusTable table = Map();
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 1, 2 }));
            Assert.That(table.Entries[1].Select(step => step.RequireScore), Is.EqualTo(new[] { 100, 600, 1100 }));
            Assert.That(table.Entries[2], Is.EqualTo(new[] { new DungeonScoreBonusTable.Step(30000, 0, 100000) }));
        });
    }

    [TestCase(0, 0)]
    [TestCase(99, 0)]
    [TestCase(100, 7500)]
    [TestCase(1000, 27500)]
    [TestCase(8600, 32000)]
    public void Meso_IsEveryStepReached(int score, int expected) {
        Assert.That(DungeonRoomRules.ScoreBonusMeso(Map().Entries[1], score), Is.EqualTo(expected));
    }

    // Only item id 0 is mesos.
    [Test]
    public void Meso_LeavesOutAnItem() {
        Assert.That(DungeonRoomRules.ScoreBonusMeso([new DungeonScoreBonusTable.Step(1, 20000001, 5)], 10), Is.EqualTo(0));
    }

    [TestCase(1, 1000, 100000 + 27500)]
    [TestCase(1, 0, 100000)]
    [TestCase(0, 1000, 100000)]
    [TestCase(9, 1000, 100000)] // a bonus the table does not have
    public void Clear_AddsTheBonusToTheRoomsMeso(int bonusId, int score, int expected) {
        var test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000001, rewardCount: 1);
        room = room with { CooldownValue = 2, Reward = room.Reward with { Meso = 100000, ScoreBonusId = bonusId } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetServerTable(Map());
        test.Start();
        GameSession session = test.Session;
        var record = test.EnterDungeon(room);
        record.State = DungeonState.Clear;
        record.BoardScore = score;
        long meso = session.Currency.Meso;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        session.Dungeon.CompleteDungeon(now);

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso - meso, Is.EqualTo(expected));
            Assert.That(session.Dungeon.UserRecord!.Rewards[DungeonRewardType.Meso], Is.EqualTo(expected));
        });

        // A clear with no reward count left pays none of it.
        session.Dungeon.CompleteDungeon(now);
        Assert.That(session.Currency.Meso - meso, Is.EqualTo(expected));
        Assert.That(test.Errors, Is.Empty);
    }

    // The score is the field's own at the clear. Later points, or a second clear, do not change it; a room without a
    // bonus keeps none.
    [TestCase(1, 700)]
    [TestCase(0, 0)]
    public void Clear_KeepsTheBoardsScoreOnce(int bonusId, int expected) {
        var test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000001, rewardCount: 1);
        room = room with { Reward = room.Reward with { ScoreBonusId = bonusId } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetServerTable(Map());
        test.Start();
        var record = test.EnterDungeon(room);
        var field = (DungeonFieldManager) test.Session.Field!;
        typeof(DungeonFieldManager).GetField("resultLogger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(field, Serilog.Log.Logger);
        test.Session.Party = (PartyManager) RuntimeHelpers.GetUninitializedObject(typeof(PartyManager));
        field.ScoreBoardScore = 700;

        field.ChangeState(DungeonState.Clear);
        field.ScoreBoardScore = 9000;
        field.ChangeState(DungeonState.Clear);

        Assert.That(record.BoardScore, Is.EqualTo(expected));
    }

    // A database ingested before the table was read gives the empty table, not an error that stops the server.
    [Test]
    public void Storage_WithoutTheRow_GivesTheEmptyTable() {
        using var context = new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        DungeonScoreBonusTable table = ServerTableMetadataStorage.Retrieve(context, ServerTableNames.DUNGEON_SCORE_BONUS, DungeonScoreBonusTable.Empty).Value;
        Assert.That(table, Is.SameAs(DungeonScoreBonusTable.Empty));
    }

    [Test]
    public void ServerStart_WarnsOnceWithoutTheRow() {
        var lines = new List<string>();
        using Serilog.Core.Logger logger = new LoggerConfiguration().WriteTo.Sink(new Lines(lines)).CreateLogger();
        GameServer.WarnWithoutScoreBonus(Map(), logger);
        Assert.That(lines, Is.Empty);
        GameServer.WarnWithoutScoreBonus(DungeonScoreBonusTable.Empty, logger);
        Assert.That(lines, Has.Count.EqualTo(1).And.One.Contains("DungeonScoreBonus.xml"));
    }

    private sealed class Lines(List<string> lines) : Serilog.Core.ILogEventSink {
        public void Emit(Serilog.Events.LogEvent logEvent) => lines.Add(logEvent.RenderMessage());
    }
}
