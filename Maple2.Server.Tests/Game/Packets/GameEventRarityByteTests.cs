using System;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Game.Packets;

// The rank byte of the rewards a game event lists. The client reads it into the reward's ItemEntity
// (GameEventBlueMarble::vfunc_4, commonfiles/gameevent.cpp:2237), whose rank starts at 1 (commonstruct_wa.cpp:41).
public class GameEventRarityByteTests {
    private static GameEvent Board(params BlueMarble.Round[] rounds) {
        var data = new BlueMarble(new ItemComponent(30001179, -1, 1, ItemTag.None), rounds, []);
        return new GameEvent(new GameEventMetadata(270005, GameEventType.BlueMarble, new DateTime(2026, 12, 1), new DateTime(2036, 12, 1),
            TimeSpan.Zero, TimeSpan.Zero, [], data, string.Empty, string.Empty, string.Empty, string.Empty));
    }

    private static (int Round, int Item, byte Rank, int Amount)[] ReadRounds(GameEvent gameEvent) {
        var writer = new ByteWriter();
        gameEvent.WriteTo(writer);
        var reader = new ByteReader(writer.Buffer, 0);
        Assert.That(reader.ReadUnicodeString(), Is.EqualTo("BlueMarble"));
        Assert.That(reader.ReadInt(), Is.EqualTo(gameEvent.Id));
        int count = reader.ReadInt();
        var rounds = new (int, int, byte, int)[count];
        for (int i = 0; i < count; i++) {
            rounds[i] = (reader.ReadInt(), reader.ReadInt(), reader.ReadByte(), reader.ReadInt());
        }
        return rounds;
    }

    // A lap reward the table keeps at -1 ("the item's own rank", a row of an older ingest) threw in a build that checks
    // overflow (every login of a Debug game server) and went out as 255 in one that does not.
    [Test]
    public void Board_UnsetRank_GoesOutAsTheEntityDefault() {
        GameEvent board = Board(
            new BlueMarble.Round(0, new ItemComponent(40100054, -1, 5, ItemTag.None)),
            new BlueMarble.Round(5, new ItemComponent(20303095, 1, 10, ItemTag.None)),
            new BlueMarble.Round(10, new ItemComponent(20303227, 4, 1, ItemTag.None)));
        Assert.That(ReadRounds(board), Is.EqualTo(new[] { (0, 40100054, (byte) 1, 5), (5, 20303095, (byte) 1, 10), (10, 20303227, (byte) 4, 1) }));
    }

    // The board reads a row's grade into the reward entity with 1 as its default (BlueMarbleEventContext::LoadRewards,
    // ItemEntity::vfunc_2), so a row without a grade is stored at -1 and goes out as rank 1 whatever the item's own rank
    // (the retail packets name rank 1 for 20303095 and 40100051, items of rank 3 and 4); a row with a grade sends it.
    [TestCase("", -1, 1)]
    [TestCase(" grade=\"0\"", -1, 1)]
    [TestCase(" grade=\"3\"", 3, 3)]
    public void IngestedRow_GoesOutAsItsGradeOrOne(string gradeAttribute, int stored, int wire) {
        var xml = new XmlDocument();
        xml.LoadXml($"<round><v round=\"5\" itemID=\"20303095\" count=\"10\"{gradeAttribute} /></round>");
        BlueMarble.Round round = ServerTableMapper.ParseBlueMarbleRound(xml.FirstChild!.ChildNodes[0]!);
        Assert.That(round.Item.Rarity, Is.EqualTo(stored));
        Assert.That(ReadRounds(Board(round)), Is.EqualTo(new[] { (5, 20303095, (byte) wire, 10) }));
    }

    [TestCase(-1, 1)]
    [TestCase(-32768, 1)]
    [TestCase(0, 0)]
    [TestCase(1, 1)]
    [TestCase(6, 6)]
    [TestCase(255, 255)]
    [TestCase(256, 255)]
    [TestCase(short.MaxValue, 255)]
    public void RarityByte_StaysInTheByte(int rarity, int expected) {
        Assert.That((int) GameEvent.RarityByte(rarity), Is.EqualTo(expected));
    }
}
