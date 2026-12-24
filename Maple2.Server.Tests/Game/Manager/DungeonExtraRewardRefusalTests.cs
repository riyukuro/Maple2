using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;

namespace Maple2.Server.Tests.Game.Manager;

// RoomDungeon mode 8, one more reward count bought with the room's coupon tickets (DungeonManager.AddExtraRewardCount):
// the refusals of the client's errors, each one RoomDungeon packet and no count added. The room and its ticket row are
// made up.
public class DungeonExtraRewardRefusalTests {
    private const int Room = 23050301;
    private TestGameSession test = null!;

    private void Start(DungeonExtraRewardTicket? ticket) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000016) with { ExtraRewardTicket = ticket };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        test.Start();
        test.TakeSent();
    }

    private static DungeonExtraRewardTicket Ticket(int max) => new(1, 1, ItemTag.FreeChannelChatCoupon, 0, max, [1, 2, 3], false);

    private void Buy(int dungeonId) => test.Session.Dungeon.AddExtraRewardCount(dungeonId);

    private SendOp[] Ops() => test.TakeSent().Select(TestGameSession.Op).ToArray();

    [Test]
    public void AnUnknownRoom_TheExtraRewardError() {
        Start(Ticket(3));
        Buy(99999999);
        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.RoomDungeon }));
    }

    [Test]
    public void ARoomWithoutATicket_TheExtraRewardError() {
        Start(null);
        Buy(Room);
        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.RoomDungeon }));
        Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.EqualTo(0));
    }

    [Test]
    public void AtTheMaximumBought_TheMaxCountError() {
        Start(Ticket(2));
        test.Session.Dungeon.Records[Room].ExtraSubClears = 2;
        test.Session.Dungeon.Records[Room].UnionCooldownTimestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        Buy(Room);
        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.RoomDungeon }));
        Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.EqualTo(2));
    }

    [Test]
    public void WithoutTheTicketItems_TheLackError() {
        Start(Ticket(3));
        Buy(Room);
        Assert.That(Ops(), Is.EqualTo(new[] { SendOp.RoomDungeon }));
        Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.EqualTo(0));
    }

    // With the ticket items the count is bought: the tickets of the next count are taken (the first count costs 1 here),
    // the record's extra clears go up and the record and the add notice are sent.
    [Test]
    public void WithTheTicketItems_TheCountIsBought() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000016) with { ExtraRewardTicket = Ticket(3) };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        ItemMetadata metadata = TestGameSession.Metadata(20000123, slotMax: 99);
        test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.FreeChannelChatCoupon } }, amount: 2);
        test.Start();
        test.TakeSent();
        int tickets() => test.Session.Item.Inventory.Find(ItemTag.FreeChannelChatCoupon).Sum(item => item.Amount);

        Buy(Room);

        Assert.Multiple(() => {
            Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.EqualTo(1));
            Assert.That(tickets(), Is.EqualTo(1));
            Assert.That(Ops().Count(op => op == SendOp.RoomDungeon), Is.EqualTo(2));
        });
    }

    // The tickets are stored taken at once: the clear that uses the count stores the record, not the bag, so tickets
    // taken in memory only came back on a crash with the extra reward paid. Before, the stored row still held both.
    [Test]
    public void TheTicketsAreStoredTaken() {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000016) with { ExtraRewardTicket = Ticket(3) };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        ItemMetadata metadata = TestGameSession.Metadata(20000123, slotMax: 99);
        test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.FreeChannelChatCoupon } }, amount: 2);
        test.Start();

        Buy(Room);

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        long characterId = test.CharacterId;
        Assert.Multiple(() => {
            Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.EqualTo(1));
            Assert.That(context.Item.Where(item => item.OwnerId == characterId && item.ItemId == 20000123).Sum(item => item.Amount),
                Is.EqualTo(1));
        });
    }

    private Maple2.Model.Game.Item StartWithTickets(int amount) {
        test = new TestGameSession();
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 50000016) with { ExtraRewardTicket = Ticket(3) };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        ItemMetadata metadata = TestGameSession.Metadata(20000123, slotMax: 99);
        Maple2.Model.Game.Item tickets = test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.FreeChannelChatCoupon } }, amount: amount);
        test.Start();
        test.TakeSent();
        return tickets;
    }

    private int StoredCount() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.DungeonRecord.Where(record => record.DungeonId == Room).Select(record => (int) record.ExtraCurrentSubClears).SingleOrDefault();
    }

    // The bought count is stored with its tickets. Before, the count was in memory only until the next session save, so
    // a crash lost it with the tickets paid.
    [Test]
    public void TheCountIsStoredWithItsTickets() {
        Maple2.Model.Game.Item tickets = StartWithTickets(2);

        Buy(Room);

        Assert.Multiple(() => {
            Assert.That(StoredCount(), Is.EqualTo(1));
            Assert.That(test.Row(tickets.Uid)?.Amount, Is.EqualTo(1));
        });
    }

    // The record cannot be written: the tickets stay and no count is held; the buy can be repeated, and one more with
    // too few tickets (the second count costs 2) buys nothing.
    [Test]
    public void ACountThatIsNotStoredTakesNoTickets() {
        Maple2.Model.Game.Item tickets = StartWithTickets(2);
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.DungeonRecord>().Any();

        Buy(Room);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(test.Session.Dungeon.Records[Room].ExtraSubClears, Is.EqualTo(0));
            Assert.That(test.Session.Item.Inventory.Get(tickets.Uid)?.Amount, Is.EqualTo(2));
            Assert.That(Ops(), Does.Contain(SendOp.RoomDungeon));
        });

        Buy(Room);
        Buy(Room);

        Assert.Multiple(() => {
            Assert.That(StoredCount(), Is.EqualTo(1));
            Assert.That(test.Row(tickets.Uid)?.Amount, Is.EqualTo(1));
        });
    }

    // The ticket stack leaves the bag between its save and the commit: nothing is given, and the rows say so at once. Before,
    // the stored count kept the buy until the next session save, so a stop before it kept that for good.
    [Test]
    public void TicketsGoneAtTheCommit_AreWrittenBack() {
        Maple2.Model.Game.Item tickets = StartWithTickets(2);
        test.LoseAtCommit(tickets.Uid);

        Buy(Room);

        Assert.Multiple(() => {
            Assert.That(test.Session.Item.Inventory.Get(tickets.Uid), Is.Null, "the tickets left at the commit");
            Assert.That(test.Session.Dungeon.Records.TryGetValue(Room, out Maple2.Model.Game.Dungeon.DungeonRecord? record) ? record.ExtraSubClears : 0, Is.Zero);
            Assert.That(StoredCount(), Is.Zero);
        });
    }

    [TearDown]
    public void TearDown() => TestGameSession.KeepAtCommit();
}
