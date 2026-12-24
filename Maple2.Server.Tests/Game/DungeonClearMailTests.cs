using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game.Manager;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// A clear's reward item goes to the bag first, and by system mail when the bag does not take it (StoredPay.Item):
// the mail of the full bag's item (system mail content 50000000) with its unread notice, the bag's item when there is
// room, the mail when the player left the field between the clear's store and its grants. The item's row is stored with
// the clear's counts, or neither is. An item given outside such a store is kept until it can be mailed.
[NonParallelizable]
public class DungeonClearMailTests {
    protected const int RoomId = 21001002;
    private const int GlobalBoxId = 10;
    protected const int RewardItem = 30000101;
    protected TestGameSession test = null!;
    protected DungeonFieldManager room = null!;
    private readonly List<string> logged = [];
    private ILogger before = null!;

    private static GlobalDropItemBoxTable.Group Group(int groupId) =>
        new(groupId, 0, 0, [new GlobalDropItemBoxTable.Group.DropCount(1, 100)], true, (MapType) 0, (Continent) 0);

    [SetUp]
    public void LogErrors() {
        logged.Clear();
        before = Log.Logger;
        // The dungeon manager's logger is taken from the global one when the session is made.
        Log.Logger = new LoggerConfiguration().WriteTo.Sink(new ErrorLines(logged)).CreateLogger();
    }

    [TearDown]
    public void RestoreLog() {
        Log.Logger = before;
        if (test != null) {
            test.FailSave = null;
        }
    }

    protected virtual TestGameSession NewSession() => new();

    protected GameSession Start(bool fullBag) {
        test = NewSession();
        test.Register(TestGameSession.Metadata(RewardItem));
        DungeonRoomMetadata metadata = TestGameSession.DungeonRoom(RoomId, 90000302) with { GroupType = DungeonGroupType.normal };
        metadata = metadata with { Reward = metadata.Reward with { UnlimitedDropBoxIds = [GlobalBoxId] } };
        test.SetTable(new DungeonRoomTable(new Dictionary<int, DungeonRoomMetadata> { [RoomId] = metadata }));
        test.SetTable(new DungeonConfigTable(new Dictionary<int, int>(),
            new Dictionary<int, DungeonMissionRankMetadata> { [1] = new(1, string.Empty, 100, []) }));
        test.SetServerTable(new IndividualDropItemTable(new Dictionary<int, IDictionary<int, IndividualDropItemTable.Entry>>()));
        test.SetServerTable(new GlobalDropItemBoxTable(
            new Dictionary<int, Dictionary<int, IList<GlobalDropItemBoxTable.Group>>> { [GlobalBoxId] = new() { [3] = [Group(3)] } },
            new Dictionary<int, IList<GlobalDropItemBoxTable.Item>> {
                [3] = [new GlobalDropItemBoxTable.Item(RewardItem, 1, 99, new GlobalDropItemBoxTable.Range<int>(1, 1), 1, 1, [], false)],
            }));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        GameSession session = test.Start();
        // Items are owned by a character, account or mail id; the in-memory database starts each at 1, so one mail
        // id is used up first (see BagSplitTests.Mail).
        using (GameStorage.Request db = test.Storage.Context()) {
            db.CreateMail(new Mail { ReceiverId = -1, Type = MailType.System, Title = "t", Content = "c" });
        }
        if (fullBag) {
            Item sample = session.Field!.ItemDrop.CreateItem(RewardItem)!;
            BagSplitTests.Bag(session, sample, (short) (session.Item.Inventory.Filter(_ => true, sample.Inventory).Count + 1), locked: 1);
        }
        DungeonRoomRecord record = test.EnterDungeon(metadata);
        record.UserResults[test.CharacterId] = session.Dungeon.UserRecord!;
        room = (DungeonFieldManager) session.Field!;
        test.TakeSent();
        return session;
    }

    private List<Mail> Mails() {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetAllMail(test.CharacterId).ToList();
    }

    protected int Mailed() => Mails().SelectMany(mail => mail.Items).Where(item => item.Id == RewardItem).Sum(item => item.Amount);

    // The bag holds the reward item when there is room, and no mail is sent.
    [Test]
    public void Clear_RoomInTheBag_TheItemGoesToTheBag() {
        GameSession session = Start(fullBag: false);

        room.ChangeState(DungeonState.Clear);

        Assert.Multiple(() => {
            Assert.That(session.Dungeon.UserRecord!.RewardItems.Select(item => item.ItemId), Is.EqualTo(new[] { RewardItem }));
            Assert.That(BagSplitTests.Held(session, RewardItem), Is.EqualTo(1));
            Assert.That(Mailed(), Is.Zero);
            Assert.That(test.World.MailNotifications, Is.Empty);
            Assert.That(logged.Concat(test.Errors), Is.Empty);
        });
    }

    // A full bag: the reward item comes as one system mail (content 50000000), and its unread notice is sent.
    [Test]
    public void Clear_FullBag_MailsTheItemWithTheNotice() {
        GameSession session = Start(fullBag: true);

        room.ChangeState(DungeonState.Clear);

        List<Mail> mails = Mails();
        Assert.Multiple(() => {
            Assert.That(BagSplitTests.Held(session, RewardItem), Is.Zero);
            Assert.That(mails.Select(mail => (mail.Type, mail.Content, mail.Items.Count)), Is.EqualTo(new[] { (MailType.System, "50000000", 1) }));
            Assert.That(Mailed(), Is.EqualTo(1));
            Assert.That(test.World.MailNotifications.Select(notice => (notice.CharacterId, notice.MailId)),
                Is.EqualTo(new[] { (test.CharacterId, mails.Single().Id) }));
            Assert.That(logged.Concat(test.Errors), Is.Empty);
        });
    }

    // The player leaves the field after the clear's records are stored and before its grants (a disconnect): the bag
    // takes no item without a field, so the item comes by mail, once.
    [Test]
    public void Clear_LeftBeforeTheGrants_MailsTheItemOnce() {
        GameSession session = Start(fullBag: false);
        test.FailSave = context => {
            if (context.ChangeTracker.Entries().Any(entry => entry.Entity.GetType().Name == nameof(DungeonRecord))) {
                session.Field = null;
            }
            return false;
        };

        room.ChangeState(DungeonState.Clear);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.Null);
            Assert.That(BagSplitTests.Held(session, RewardItem), Is.Zero);
            Assert.That(Mailed(), Is.EqualTo(1));
            Assert.That(test.World.MailNotifications, Has.Count.EqualTo(1));
            Assert.That(logged.Concat(test.Errors), Is.Empty);
        });
    }

    // The item's row and the counts are one store: a row that is not written gives nothing and counts nothing, and an
    // error line names the room and the character. The next clear pays.
    [TestCase(true)]
    [TestCase(false)]
    public void Clear_TheItemRowFails_GivesAndCountsNothing(bool fullBag) {
        GameSession session = Start(fullBag);
        test.FailSave = NewItemRow;

        room.ChangeState(DungeonState.Clear);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(BagSplitTests.Held(session, RewardItem), Is.Zero);
            Assert.That(Mailed(), Is.Zero);
            Assert.That(test.World.MailNotifications, Is.Empty);
            Assert.That(session.Dungeon.UserRecord!.RewardItems, Is.Empty);
            Assert.That(session.Dungeon.Records.Values.Sum(record => record.TotalClears), Is.Zero);
            Assert.That(logged.Where(line => line.Contains("not stored, no reward given")
                                             && line.Contains(RoomId.ToString()) && line.Contains(test.CharacterId.ToString())),
                Has.Exactly(1).Items);
        });
    }

    private static bool NewItemRow(DbContext context) => context.ChangeTracker.Entries()
        .Any(entry => entry.State == EntityState.Added && entry.Entity.GetType().Name == "Item");

    private void GiveOwed(GameSession session) => session.Item.AddOrKeep(session.Field!.ItemDrop.CreateItem(RewardItem)!, true);

    // An item whose mail was not stored is still owed: it is mailed at the session's next save, or at its end, and once
    // only. Before, it was lost.
    [TestCase(false)]
    [TestCase(true)]
    public void Item_FullBagAndTheMailFails_IsMailedLaterOnce(bool sessionEnds) {
        GameSession session = Start(fullBag: true);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item");
        GiveOwed(session);
        // Still failing at the next save: the item stays owed.
        session.SessionSave();
        Assert.That(Mails(), Is.Empty);
        test.FailSave = null;

        if (sessionEnds) {
            typeof(GameSession).GetMethod("LastSave", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
        } else {
            session.SessionSave();
        }
        int mailed = Mailed();
        session.SessionSave();

        Assert.Multiple(() => {
            Assert.That(mailed, Is.EqualTo(1));
            Assert.That(Mailed(), Is.EqualTo(1));
            Assert.That(BagSplitTests.Held(session, RewardItem), Is.Zero);
            Assert.That(test.World.MailNotifications, Has.Count.EqualTo(1));
        });
    }

    // An item that is still not mailed when the session ends is named in the log with its owner.
    [Test]
    public void Item_FullBagAndEveryMailFails_LogsTheLostItem() {
        GameSession session = Start(fullBag: true);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item");
        GiveOwed(session);

        typeof(GameSession).GetMethod("LastSave", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);

        Assert.That(logged.Where(line => line.Contains("lost, the session ends")
                                         && line.Contains(RewardItem.ToString()) && line.Contains(test.CharacterId.ToString())),
            Has.Exactly(1).Items);
    }

    // The mail's item row is stored but the answer is lost, and the mail cannot be deleted either: the next save finds
    // the item in that mail and does not mail it again. Before, the player had it twice.
    [Test]
    public void KeptItem_StoredThoughItsWriteFailed_IsNotMailedTwice() {
        GameSession session = Start(fullBag: true);
        bool storing = false;
        test.FailSave = context => {
            if (storing) {
                return false;
            }
            Maple2.Database.Model.Item? row = context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
                .FirstOrDefault(entry => entry.State == EntityState.Added)?.Entity;
            if (row != null) {
                storing = true;
                using var other = new Ms2Context(test.Options);
                other.Item.Add(row);
                other.SaveChanges();
                storing = false;
                return true;
            }
            return context.ChangeTracker.Entries<Maple2.Database.Model.Mail>().Any(entry => entry.State == EntityState.Deleted);
        };
        GiveOwed(session);
        test.FailSave = null;
        Assert.That(Mailed(), Is.EqualTo(1), "the write is stored");

        session.SessionSave();

        Assert.Multiple(() => {
            Assert.That(Mailed(), Is.EqualTo(1));
            Assert.That(Mails(), Has.Count.EqualTo(1));
            Assert.That(test.World.MailNotifications, Has.Count.EqualTo(1));
        });
    }

    // AddOrKeep: neither the bag nor the mail can store the item, so the session keeps it, and its next save mails it
    // once.
    [Test]
    public void AddOrKeep_BagAndMailFail_IsMailedAtTheNextSaveOnce() {
        GameSession session = Start(fullBag: false);
        test.FailSave = TestGameSession.NewItem(RewardItem);
        Assert.That(session.Item.AddOrKeep(session.Field!.ItemDrop.CreateItem(RewardItem)!, true), Is.False);
        test.FailSave = null;
        Assert.That(Mailed() + BagSplitTests.Held(session, RewardItem), Is.Zero);

        session.SessionSave();
        session.SessionSave();

        Assert.That(Mailed(), Is.EqualTo(1));
        Assert.That(BagSplitTests.Held(session, RewardItem), Is.Zero);
    }

    // A caller's own step that throws after the kept item is mailed does not have it mailed again at each save.
    [Test]
    public void KeptItem_CallerThrowsAfterTheMail_IsMailedOnce() {
        GameSession session = Start(fullBag: true);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item");
        session.Item.MailOrKeep(session.Field!.ItemDrop.CreateItem(RewardItem)!, _ => throw new System.InvalidOperationException("caller"));
        test.FailSave = null;

        session.SessionSave();
        session.SessionSave();

        Assert.That(Mailed(), Is.EqualTo(1));
    }

    // An item given after the session's last mail run (a field's reward to a player who is leaving) is not kept, as
    // nothing would mail it: the log names it as lost. Before, it was gone with only "kept" in the log.
    [Test]
    public void Item_NotMailedAfterTheLastRun_IsLoggedAsLost() {
        GameSession session = Start(fullBag: true);
        Item item = session.Field!.ItemDrop.CreateItem(RewardItem)!;
        typeof(GameSession).GetMethod("LastSave", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(session, null);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item");

        session.Item.MailOrKeep(item);

        Assert.That(logged.Where(line => line.Contains("lost, the session ends") && line.Contains(RewardItem.ToString())), Has.Exactly(1).Items);
    }

    private sealed class ErrorLines(List<string> errors) : Serilog.Core.ILogEventSink {
        public void Emit(LogEvent logEvent) {
            if (logEvent.Level >= LogEventLevel.Error) {
                errors.Add(logEvent.RenderMessage());
            }
        }
    }
}
