using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game;

// Room 25008001 as the KR row has it (a weekly cooldown, day 6). A Dark Stream room's scripts have no dungeon clear,
// so its run counts against the room's rewardCount when the last round is cleared (DungeonManager.CountDarkStreamRun):
// each run takes a count and sends the room records, and a run with no count left gives no reward and leaves the
// records alone.
public class DarkStreamRunCountTests {
    private const int Room = 25008001;
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private GameSession Enter(int rewardCount) {
        DungeonRoomMetadata room = TestGameSession.DungeonRoom(Room, 2000350, rewardCount) with {
            GroupType = DungeonGroupType.darkStream, CooldownType = DungeonCooldownType.dayOfWeeks, CooldownValue = 6,
        };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [Room] = room }));
        GameSession session = test.Start();
        test.EnterDungeon(room);
        test.TakeSent();
        return session;
    }

    [Test]
    public void EachRun_TakesACount_UntilNoneIsLeft() {
        GameSession session = Enter(rewardCount: 2);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        Assert.That(session.Dungeon.CountDarkStreamRun(session.Field, now), Is.True);
        Assert.That(test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon), Is.EqualTo(2));
        Assert.That(session.Dungeon.CountDarkStreamRun(session.Field, now + 1), Is.True);
        DungeonRecord record = session.Dungeon.Records[Room];
        Assert.That(record.UnionClears, Is.EqualTo(2));
        Assert.That(record.TotalClears, Is.EqualTo(2));
        test.TakeSent();

        Assert.That(session.Dungeon.CountDarkStreamRun(session.Field, now + 2), Is.False);
        Assert.That(record.UnionClears, Is.EqualTo(2));
        Assert.That(record.TotalClears, Is.EqualTo(2));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon), Is.Empty);
    }

    // Outside a dungeon room (a test field running the scripts) there is no count to take, and the reward is given.
    [Test]
    public void OutsideADungeonRoom_GivesTheReward() {
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata>()));
        GameSession session = test.Start();

        Assert.That(session.Dungeon.CountDarkStreamRun(session.Field, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), Is.True);
        Assert.That(session.Dungeon.Records, Is.Empty);
    }

    // The room entered last stays set after the player leaves it: a run on another field takes none of its counts,
    // even with none left, and the reward is given.
    [Test]
    public void RunOutsideTheEnteredRoom_TakesNoCountOfIt() {
        GameSession session = Enter(rewardCount: 1);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.That(session.Dungeon.CountDarkStreamRun(session.Field, now), Is.True);
        DungeonRecord record = session.Dungeon.Records[Room];
        test.EnterMap(TestGameSession.Map(2000498));
        test.TakeSent();

        Assert.That(session.Dungeon.CountDarkStreamRun(session.Field, now + 1), Is.True);
        Assert.That(record.UnionClears, Is.EqualTo(1));
        Assert.That(record.TotalClears, Is.EqualTo(1));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.RoomDungeon), Is.Empty);
    }

    // A room field of the player's room (its lobby is the room's lobby) counts as the lobby does.
    [Test]
    public void RunOnARoomFieldOfTheRoom_Counts() {
        GameSession session = Enter(rewardCount: 2);
        var roomField = test.AddRoomField(2000350);

        Assert.That(session.Dungeon.CountDarkStreamRun(roomField, DateTimeOffset.UtcNow.ToUnixTimeSeconds()), Is.True);
        Assert.That(session.Dungeon.Records[Room].UnionClears, Is.EqualTo(1));
    }

    private int StoredTotalClears(GameSession session) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetDungeonRecords(session.CharacterId).TryGetValue(Room, out DungeonRecord? record) ? record.TotalClears : 0;
    }

    private const int FirstClearTrophy = 22000911;

    private void FailRecords() =>
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.DungeonRecord>()
            .Any(entry => entry.State is EntityState.Added or EntityState.Modified);

    private void FailEveryWrite() =>
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State is EntityState.Added or EntityState.Modified);

    // TakeDarkStreamRun: the count taken is in the database before the reward is given, so a crash after the reward
    // cannot give it back; a count not stored gives no reward and is not used up, and the client gets the records as they
    // are. A first clear it reported goes back too: the next run is the first.
    [Test]
    public void TakeRun_StoresTheCountBeforeTheReward() {
        GameSession session = Enter(rewardCount: 3);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        test.AddAchievement(TestGameSession.Trophy(FirstClearTrophy, ConditionType.dungeon_first_clear, [5], [Room]));

        FailRecords();
        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now), Is.False);
        test.FailSave = null;
        test.Errors.Clear();
        session.Dungeon.Records.TryGetValue(Room, out DungeonRecord? record);
        Assert.That((record?.TotalClears ?? 0, record?.UnionClears ?? 0), Is.EqualTo((0, 0)));
        Assert.That(test.TrophyCounter(FirstClearTrophy) ?? 0, Is.Zero);
        byte[] load = DungeonRoomPacket.Load(session.Dungeon.Records).ToArray();
        Assert.That(test.TakeSent().Any(packet => packet.SequenceEqual(load)), Is.True);

        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now), Is.True);
        Assert.That(StoredTotalClears(session), Is.EqualTo(1));
        Assert.That(test.TrophyCounter(FirstClearTrophy), Is.EqualTo(1));

        FailRecords();
        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now + 1), Is.False);
        Assert.That(session.Dungeon.Records[Room].TotalClears, Is.EqualTo(1));
        test.FailSave = null;
        Assert.That(StoredTotalClears(session), Is.EqualTo(1));
        test.Errors.Clear();
    }

    // The run's exp, mesos and habi are stored with its count, and told when the caller asks: a crash as soon as the
    // count is stored leaves them there. A store refused at the exp gives none of them.
    [Test]
    public void TakeRun_StoresThePayWithTheCount() {
        GameSession session = Enter(rewardCount: 3);
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long> { [1] = 100000 }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetServerTable(new ConstantsTable(HabiTokenMax: 1000));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (long, long, long) InMemory() => (session.Player.Value.Character.Exp, session.Currency.Meso, session.Currency[CurrencyType.HaviFruit]);
        (int, long, long, long) Stored() {
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            Maple2.Database.Model.Character row = context.Character.AsNoTracking().Single(character => character.Id == test.CharacterId);
            return (StoredTotalClears(session), row.Experience.Exp, row.Currency.Meso, row.Currency.HaviFruit);
        }
        (StoredPay Pay, Action[] Tell) Pay() {
            var pay = new StoredPay(session);
            return (pay, [pay.Exp(300, ExpMessageCode.s_msg_take_exp), pay.Mesos(700), pay.Tokens(CurrencyType.HaviFruit, 5)]);
        }

        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Character>()
            .Any(entry => entry.State == EntityState.Modified && entry.Entity.Experience.Exp == 300);
        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now, Pay().Pay), Is.False);
        test.FailSave = null;
        test.Errors.Clear();
        Assert.That(InMemory(), Is.EqualTo((0L, 0L, 0L)));

        (int, long, long, long)? crash = null;
        test.World.OnRelease = () => crash ??= Stored();
        test.TakeSent();
        (StoredPay taken, Action[] tell) = Pay();
        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now + 1, taken), Is.True);
        Assert.That(crash, Is.EqualTo((1, 300L, 700L, 5L)));
        Assert.That(InMemory(), Is.EqualTo((300L, 700L, 5L)));
        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.ExpUp).And.Not.Contain(SendOp.Meso).And.Not.Contain(SendOp.CurrencyToken));
        foreach (Action step in tell) {
            step();
        }
        Assert.That(InMemory(), Is.EqualTo((300L, 700L, 5L)), "told, not given again");
        Assert.That(test.TakeSentOps(), Does.Contain(SendOp.ExpUp).And.Contain(SendOp.Meso).And.Contain(SendOp.CurrencyToken));
    }

    // The run's store stopped at its commit. before: neither the count nor the pay is stored or given, and the
    // next run pays its own; after: both are stored, and given once.
    [TestCase(false)]
    [TestCase(true)]
    public void AStopAtTheCommit_PaysOnceWithTheCount(bool kept) {
        test = new TestGameSession(ScratchDatabase.Options());
        GameSession session = Enter(rewardCount: 3);
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>>(), new Dictionary<int, long> { [1] = 100000 }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetServerTable(new ConstantsTable(HabiTokenMax: 1000));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (int, long, long) Stored() => (StoredTotalClears(session), test.StoredCharacter().Exp, test.StoredMeso());
        (long, long) InMemory() => (session.Player.Value.Character.Exp, session.Currency.Meso);
        bool Take() {
            var pay = new StoredPay(session);
            pay.Exp(300, ExpMessageCode.s_msg_take_exp);
            pay.Mesos(700);
            return session.Dungeon.TakeDarkStreamRun(session.Field, now, pay);
        }
        int before = StoredTotalClears(session);

        ScratchDatabase.WithCommitStopped(kept, () => Assert.That(Take(), Is.EqualTo(kept)));

        if (!kept) {
            Assert.That((Stored(), InMemory()), Is.EqualTo(((before, 0L, 0L), (0L, 0L))));
            Assert.That(Take(), Is.True);
        }
        Assert.That((Stored(), InMemory()), Is.EqualTo(((before + 1, 300L, 700L), (300L, 700L))));
    }

    // The run's item has its row in the same store: with the count, or not at all; in the bag when the caller asks.
    [TestCase(false)]
    [TestCase(true)]
    public void AStopAtTheCommit_StoresTheItemWithTheCount(bool kept) {
        const int reward = 20000009;
        test = new TestGameSession(ScratchDatabase.Options());
        test.Register(TestGameSession.Metadata(reward));
        GameSession session = Enter(rewardCount: 3);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        (int, int) Stored() {
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            return (StoredTotalClears(session), context.Item.Count(row => row.OwnerId == test.CharacterId && row.ItemId == reward));
        }
        (int clears, int items) = Stored();
        var pay = new StoredPay(session);
        Action hand = pay.Item(new Item(TestGameSession.Metadata(reward)));

        ScratchDatabase.WithCommitStopped(kept, () => Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now, pay), Is.EqualTo(kept)));

        int given = kept ? 1 : 0;
        Assert.That(Stored(), Is.EqualTo((clears + given, items + given)));
        Assert.That(Manager.BagSplitTests.Held(session, reward), Is.Zero);
        if (kept) {
            hand();
            Assert.That(Manager.BagSplitTests.Held(session, reward), Is.EqualTo(1));
            Assert.That(Stored(), Is.EqualTo((clears + 1, items + 1)));
        }
        test.Errors.Clear();
    }

    // Two mesos of one pay: the client shows each as the difference to the balance it holds.
    [Test]
    public void APaysMesos_AreToldOneByOne() {
        GameSession session = Enter(rewardCount: 1);
        session.Currency.Meso = 10;
        test.TakeSent();
        var pay = new StoredPay(session);
        Action first = pay.Mesos(100), second = pay.Mesos(50);
        pay.AddUnstored();
        first();
        second();

        Assert.That(session.Currency.Meso, Is.EqualTo(160));
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Meso).Select(packet => BitConverter.ToInt64(packet, 2)),
            Is.EqualTo(new[] { 110L, 160L }));
    }

    // A run that takes no count (outside the player's room) has nothing to store: a store that would fail does not
    // withhold its reward.
    [Test]
    public void TakeRun_OutsideTheRoom_PaysWithoutAStore() {
        GameSession session = Enter(rewardCount: 1);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now), Is.True);
        test.EnterMap(TestGameSession.Map(2000498));
        test.TakeSent();

        FailEveryWrite();
        Assert.That(session.Dungeon.TakeDarkStreamRun(session.Field, now + 1), Is.True);
        test.FailSave = null;
    }
}
