using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// Rows at owner 0 (GameStorage.SweepUnownedItems) and a save that meets an item row that is gone. The World's start
// deleted every row at owner 0, also of an item on the ground or in a buy-back list of a Game server that kept running;
// the next save of whoever picked it up stored nothing at all. With MS2_TEST_GAME_DB (the connection string of a scratch
// MySQL game database) on it, else on the in-memory store.
public class MissingItemRowTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private const int ItemId = 50000321;
    private const int OtherItemId = 50000322;
    private const long OtherOwner = 7_400_000_000_020;

    private TestGameSession test = null!;
    private IDisposable? held;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession(Connection == null ? null
            : new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options);
        held = GameStorage.HoldOwners(test.AccountId, test.CharacterId);
    }

    [TearDown]
    public void TearDown() => held?.Dispose();

    private Item Store(int id = ItemId, int amount = 3) => test.Store(TestGameSession.Metadata(id), amount);

    private bool Save(long owner, params Item[] items) {
        using GameStorage.Request db = test.Storage.Context();
        return db.SaveItems(owner, items);
    }

    private (int Marked, int Deleted) Sweep(DateTime now) {
        using GameStorage.Request db = test.Storage.Context();
        return db.SweepUnownedItems(now);
    }

    private (long Owner, int Amount)? Stored(long uid) {
        using var context = new Ms2Context(test.Options);
        Maple2.Database.Model.Item? row = context.Item.AsNoTracking().SingleOrDefault(item => item.Id == uid);
        return row == null ? null : (row.OwnerId, row.Amount);
    }

    private void DeleteRow(long uid) {
        using var context = new Ms2Context(test.Options);
        context.Item.Remove(context.Item.AsTracking().Single(item => item.Id == uid));
        context.SaveChanges();
    }

    // The row goes to another owner through another item object, as a trade or a pickup elsewhere writes it.
    private void GiveAway(long uid) {
        Item copy;
        using (GameStorage.Request db = test.Storage.Context()) {
            copy = db.GetItem(uid)!;
        }
        Assume.That(Save(OtherOwner, copy), Is.True);
    }

    private static (long, int)? Row(long owner, int amount) => (owner, amount);

    // Whatever starts when: a row that came to owner 0 is there for a week after a World first saw it.
    [Test]
    public void Sweep_DeletesARowOnlyAfterItsWeek() {
        DateTime now = DateTime.Now;
        Item dropped = Store();
        Item kept = Store(OtherItemId);
        Assume.That(Save(0, dropped), Is.True);

        Sweep(now);
        Sweep(now.AddMinutes(1));
        Assert.That(Stored(dropped.Uid), Is.EqualTo(Row(0, 3)), "World started twice");
        Sweep(now + GameStorage.Request.UnownedItemLife - TimeSpan.FromMinutes(1));
        Assert.That(Stored(dropped.Uid), Is.EqualTo(Row(0, 3)), "a minute before its week is over");
        Sweep(now + GameStorage.Request.UnownedItemLife + TimeSpan.FromMinutes(1));
        Assert.Multiple(() => {
            Assert.That(Stored(dropped.Uid), Is.Null, "after its week");
            Assert.That(Stored(kept.Uid), Is.EqualTo(Row(test.CharacterId, 3)), "an owned row");
        });
    }

    // Picked up and dropped again between two sweeps: a new week.
    [Test]
    public void Sweep_ARowWrittenAgainHasANewWeek() {
        DateTime now = DateTime.Now;
        Item item = Store();
        Assume.That(Save(0, item), Is.True);
        Sweep(now);
        Assume.That(Save(test.CharacterId, item), Is.True);
        Sweep(now.AddDays(3));
        Assume.That(Save(0, item), Is.True);

        Sweep(now.AddDays(8));
        Assert.That(Stored(item.Uid), Is.EqualTo(Row(0, 3)));
        Sweep(now.AddDays(16));
        Assert.That(Stored(item.Uid), Is.Null);
    }

    // The last write was this object's, to owner 0: nobody else can have had it, so it is written again.
    [Test]
    public void DroppedItemWhoseRowIsGone_IsWrittenAgain() {
        Item item = Store();
        Item other = Store(OtherItemId);
        Assume.That(Save(0, item), Is.True);
        DeleteRow(item.Uid);

        other.Amount = 7;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveItems(test.CharacterId, item, other), Is.True);
            Assert.That(db.FailedSaves, Is.Zero);
            Assert.That(db.GoneItems, Is.Empty);
        }
        Assert.Multiple(() => {
            Assert.That(Stored(item.Uid), Is.EqualTo(Row(test.CharacterId, 3)));
            Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, 7)));
        });
    }

    // Another write since (another owner may have had it and used it up): not written again, whatever this object holds.
    [TestCase(false)]
    [TestCase(true)]
    public void ItemThatMayHaveHadAnotherOwner_IsNotWrittenAgain(bool leaveOut) {
        Item item = Store();
        Item other = Store(OtherItemId);
        Assume.That(Save(0, item), Is.True);
        GiveAway(item.Uid);
        DeleteRow(item.Uid);

        other.Amount = 7;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.LeaveOutGoneRows = leaveOut;
            Assert.That(db.SaveItems(test.CharacterId, item, other), Is.EqualTo(leaveOut));
            Assert.That(db.FailedSaves, Is.EqualTo(leaveOut ? 0 : 1));
            Assert.That(db.GoneItems, Is.EqualTo(new[] { item.Uid }));
        }
        Assert.That(Stored(item.Uid), Is.Null);
        Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, leaveOut ? 7 : 3)));
        // Left out for good, and never made again by a later save.
        using (GameStorage.Request db = test.Storage.Context()) {
            db.LeaveOutGoneRows = true;
            Assert.That(db.SaveItems(test.CharacterId, item, other) && db.SaveItems(0, item), Is.True);
        }
        Assert.That(Stored(item.Uid), Is.Null);
        Assert.That(Save(OtherOwner, item), Is.False, "a trade, mail or sale of it");
    }

    // An item of the character itself whose row is gone: the row had an owner, so it is not written again.
    [Test]
    public void OwnedItemWhoseRowIsGone_IsNotWrittenAgain() {
        Item item = Store();
        Assume.That(Save(test.CharacterId, item), Is.True);
        DeleteRow(item.Uid);
        item.Amount = 2;
        Assert.That(Save(test.CharacterId, item), Is.False);
        Assert.That(Stored(item.Uid), Is.Null);
    }

    // The whole session save: the character, the wallet and the other items are stored without the one item.
    [TestCase(false)]
    [TestCase(true)]
    public void SessionSave_StoresTheRest(bool copied) {
        Item item = Store();
        Item other = Store(OtherItemId);
        GameSession session = BackgroundSaveTests.Playing(test);
        Assume.That(session.SessionSave(), Is.True, "first save");
        DeleteRow(item.Uid);
        session.Item.Inventory.Get(item.Uid)!.Amount = 2;
        session.Item.Inventory.Get(other.Uid)!.Amount = 9;
        session.Currency.Meso = 4321;

        if (copied) {
            // As the background save: the copies are written after the state was read.
            using GameStorage.Request db = test.Storage.Context();
            db.LeaveOutGoneRows = true;
            db.BeginCopy();
            Assert.That(db.SavePlayer(session.Player) && db.SaveItems(test.CharacterId, session.Item.Inventory.Get(item.Uid)!, session.Item.Inventory.Get(other.Uid)!), Is.True);
            db.EndCopy();
            db.BeginTransaction();
            Assert.That(db.WriteCopy() && db.FailedSaves == 0 && db.Commit(), Is.True);
        } else {
            Assert.That(session.SessionSave(), Is.True);
        }

        Assert.Multiple(() => {
            Assert.That(test.StoredMeso(), Is.EqualTo(4321));
            Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, 9)));
            Assert.That(Stored(item.Uid), Is.Null);
        });
        session.Item.Inventory.Get(other.Uid)!.Amount = 8;
        Assert.That(session.SessionSave(), Is.True, "the save after it");
        Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, 8)));
    }

    // A new run of an event deletes its quests' rows (BeginEventRun) while the session holds them.
    [TestCase(false)]
    [TestCase(true)]
    public void QuestWhoseRowIsGone_IsLeftOutOfASessionSave(bool leaveOut) {
        test.Start();
        const int goneId = 91000901;
        const int keptId = 91000902;
        Quest gone = test.SetQuest(goneId, QuestState.Started);
        Quest kept = test.SetQuest(keptId, QuestState.Started);
        long owner = kept.Metadata.Basic.Account > 0 ? test.AccountId : test.CharacterId;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assume.That(db.DeleteQuest(owner, goneId), Is.True);
        }
        kept.CompletionCount = 4;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.LeaveOutGoneRows = leaveOut;
            Assert.That(db.SaveQuests(owner, [gone, kept]), Is.EqualTo(leaveOut));
            Assert.That(db.FailedSaves, Is.EqualTo(leaveOut ? 0 : 1));
        }
        using var context = new Ms2Context(test.Options);
        Assert.That(context.Quest.AsNoTracking().Any(quest => quest.OwnerId == owner && quest.Id == goneId), Is.False);
        Assert.That(context.Quest.AsNoTracking().Single(quest => quest.OwnerId == owner && quest.Id == keptId).CompletionCount, Is.EqualTo(leaveOut ? 4 : 0));
    }

    // A clock that was ahead for a while: its times would keep their rows until that day came.
    [Test]
    public void Sweep_ATimeAheadOfTheClockIsSetAgain() {
        DateTime now = DateTime.Now;
        Item item = Store();
        Assume.That(Save(0, item), Is.True);
        Sweep(now.AddYears(5));
        Sweep(now);
        Sweep(now.AddDays(6));
        Assert.That(Stored(item.Uid), Is.EqualTo(Row(0, 3)), "its week starts with the right clock");
        Sweep(now.AddDays(8));
        Assert.That(Stored(item.Uid), Is.Null);
    }

    // The items of a deleted mail: the week starts with the delete, however old their rows are.
    [Test]
    public void DeletedMail_ItsItemsHaveTheirWeek() {
        DateTime now = DateTime.Now;
        Item item = Store();
        long mailId;
        using (GameStorage.Request db = test.Storage.Context()) {
            Mail mail = db.CreateMail(new Mail { ReceiverId = test.CharacterId, SenderName = "", Title = "", Content = "" })!;
            mailId = mail.Id;
            Assume.That(db.SaveItems(mailId, item), Is.True);
        }
        using (var context = new Ms2Context(test.Options)) {
            context.Item.AsTracking().Single(row => row.Id == item.Uid).LastModified = now.AddDays(-30);
            context.SaveChanges();
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.DeleteMail(mailId, test.CharacterId), Is.True);
        }
        Sweep(now);
        Assert.That(Stored(item.Uid), Is.EqualTo(Row(0, 3)));
        Sweep(now.AddDays(8));
        Assert.That(Stored(item.Uid), Is.Null);
    }

    // The row went to another owner while this object still says it is its own (an account entered twice, a session whose
    // place another took): a write by the row's id alone would take the item from that owner, or make it two.
    [TestCase(false)]
    [TestCase(true)]
    public void ItemThatIsAnotherOwners_IsNotTakenBack(bool leaveOut) {
        Item item = Store();
        Item other = Store(OtherItemId);
        Assume.That(Save(test.CharacterId, item, other), Is.True);
        GiveAway(item.Uid);

        for (int round = 1; round <= 2; round++) {
            item.Amount = 10 + round;
            other.Amount = 20 + round;
            using GameStorage.Request db = test.Storage.Context();
            db.LeaveOutGoneRows = leaveOut;
            Assert.That(db.SaveItems(test.CharacterId, item, other), Is.EqualTo(leaveOut), $"round {round}");
            Assert.That(db.FailedSaves, Is.EqualTo(leaveOut ? 0 : 1));
            Assert.That(db.LeftOutItems, Is.EqualTo(leaveOut ? new[] { item.Uid } : Array.Empty<long>()));
            Assert.That(Stored(item.Uid), Is.EqualTo(Row(OtherOwner, 3)));
            Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, leaveOut ? 20 + round : 3)));
        }
        Assert.That(Save(0, item), Is.False, "a drop of it");
        Assert.That(Save(OtherOwner + 1, item), Is.False, "a trade or mail of it");
        Assert.That(Stored(item.Uid), Is.EqualTo(Row(OtherOwner, 3)));
    }

    // The same inside a purchase's own transaction: what was stored before it goes back with it.
    [Test]
    public void ItemThatIsAnotherOwners_RefusesTheTransaction() {
        if (Connection == null) {
            Assert.Ignore("the in-memory store has no rollback: set MS2_TEST_GAME_DB");
        }
        Item item = Store();
        Item other = Store(OtherItemId);
        Assume.That(Save(test.CharacterId, item, other), Is.True);
        GiveAway(item.Uid);
        other.Amount = 9;
        item.Amount = 9;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginTransaction();
            Assert.That(db.SaveItems(test.CharacterId, other), Is.True);
            Assert.That(db.SaveItems(test.CharacterId, item), Is.False);
            Assert.That(db.FailedSaves, Is.EqualTo(1));
        }
        Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, 3)));
        Assert.That(Stored(item.Uid), Is.EqualTo(Row(OtherOwner, 3)));
    }

    // Every place an item goes to and comes back from with one object is no other owner's.
    [Test]
    public void ItemThatGoesAroundWithItsObject_IsWritten() {
        Item item = Store();
        foreach (long owner in new[] { test.CharacterId, 0, test.CharacterId, test.AccountId, test.CharacterId, OtherOwner, test.CharacterId }) {
            item.Amount++;
            Assert.That(Save(owner, item), Is.True);
            Assert.That(Stored(item.Uid), Is.EqualTo(Row(owner, item.Amount)));
        }
    }

    public enum Loss { Gone, OtherOwners }
    public enum Place { Bag, Worn, Storage, Furnishing }

    // What a session save leaves out is not the player's: it leaves the session with that save, before it can be used
    // up, or be merged with a stack that is stored.
    [Test]
    public void SessionSave_LeftOutItemLeavesTheSession([Values] Loss loss, [Values] Place place) {
        Item item = place == Place.Worn
            ? test.Store(TestGameSession.Metadata(ItemId, EquipSlot.CP), 1, ItemGroup.Gear, EquipSlot.CP)
            : Store();
        Item other = Store(OtherItemId);
        GameSession session = BackgroundSaveTests.Playing(test);
        Assume.That(session.SessionSave(), Is.True, "first save");
        Item held;
        switch (place) {
            case Place.Storage:
                session.Storage = new StorageManager(session);
                session.Storage.Deposit(item.Uid, -1, item.Amount);
                held = Items(session.Storage, "items").Get(item.Uid)!;
                break;
            case Place.Furnishing:
                Assume.That(session.Item.Inventory.Remove(item.Uid, out Item? furnishing), Is.True);
                Items(session.Item.Furnishing, "storage").Add(held = furnishing!);
                break;
            default:
                held = (session.Item.Inventory.Get(item.Uid) ?? session.Item.Equips.Get(item.Uid))!;
                break;
        }
        Assume.That(held, Is.Not.Null);
        Assume.That(session.SessionSave(), Is.True, "a save where it lies");
        if (loss == Loss.Gone) {
            DeleteRow(item.Uid);
        } else {
            GiveAway(item.Uid);
        }
        held.Amount += 4;
        session.Item.Inventory.Get(other.Uid)!.Amount = 9;
        test.TakeSent();

        Assert.That(session.SessionSave(), Is.True);

        string[] sent = test.TakeSent().Select(Convert.ToHexString).ToArray();
        byte[] removed = place switch {
            Place.Storage => StorageInventoryPacket.Remove(item.Uid).ToArray(),
            Place.Furnishing => FurnishingStoragePacket.Remove(item.Uid).ToArray(),
            _ => ItemInventoryPacket.Remove(item.Uid).ToArray(),
        };
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(item.Uid) ?? session.Item.Equips.Get(item.Uid), Is.Null);
            Assert.That(Items(session.Item.Furnishing, "storage").Get(item.Uid), Is.Null);
            Assert.That(session.Storage == null ? null : Items(session.Storage, "items").Get(item.Uid), Is.Null);
            Assert.That(sent, Does.Contain(Convert.ToHexString(removed)));
            Assert.That(session.Item.Inventory.Get(other.Uid)!.Amount, Is.EqualTo(9));
            Assert.That(Stored(other.Uid), Is.EqualTo(Row(test.CharacterId, 9)));
            Assert.That(Stored(item.Uid), Is.EqualTo(loss == Loss.Gone ? null : Row(OtherOwner, item.Amount)));
        });
        Assert.That(session.SessionSave(), Is.True, "the save after it");
        Assert.That(test.Errors, Is.Empty);
    }

    private static ItemCollection Items(object manager, string field) =>
        (ItemCollection) manager.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;

    private static IDictionary<int, Quest> Quests(GameSession session, string field) =>
        (IDictionary<int, Quest>) typeof(QuestManager).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session.Quest)!;

    // The quest a new run of its event deleted leaves the session with the save that finds its row gone; one accepted
    // again before the session heard of it stays.
    [TestCase(false)]
    [TestCase(true)]
    public void SessionSave_QuestWhoseRowIsGoneLeavesTheSession(bool acceptedAgain) {
        GameSession session = BackgroundSaveTests.Playing(test);
        const int questId = 91000903;
        Quest quest = test.SetQuest(questId, QuestState.Started);
        // SetQuest holds it with the account's; a quest of the character is held where its row is.
        long owner = quest.Metadata.Basic.Account > 0 ? test.AccountId : test.CharacterId;
        Quests(session, "accountValues").Remove(questId);
        Quests(session, owner == test.AccountId ? "accountValues" : "characterValues")[questId] = quest;
        Assume.That(session.SessionSave(), Is.True, "first save");
        using (GameStorage.Request db = test.Storage.Context()) {
            Assume.That(db.DeleteQuest(owner, questId), Is.True);
        }
        quest.CompletionCount = 4;
        test.TakeSent();
        if (acceptedAgain) {
            using (GameStorage.Request db = test.Storage.Context()) {
                db.CreateQuest(owner, quest);
                Assert.That(db.StoredQuests(owner, [questId]), Is.EqualTo(new[] { questId }));
            }
            session.Quest.DropGone([(owner, questId)]);
        } else {
            Assert.That(session.SessionSave(), Is.True);
        }
        string[] sent = test.TakeSent().Select(Convert.ToHexString).ToArray();
        string reset = Convert.ToHexString(QuestPacket.Reset(questId).ToArray());
        Assert.That(sent, acceptedAgain ? Does.Not.Contain(reset) : Does.Contain(reset));
        Assert.That(Quests(session, owner == test.AccountId ? "accountValues" : "characterValues").ContainsKey(questId), Is.EqualTo(acceptedAgain));
        Assert.That(session.SessionSave(), Is.True, "the save after it");
        Assert.That(test.Errors, Is.Empty);
    }
}
