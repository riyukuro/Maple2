using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using StoredItem = Maple2.Model.Game.Item;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.Manager;

// A furnishing item goes into furnishing storage, all of it or none (InventoryManager.Add), so the room checks
// before an add (CanAdd, HasRoomFor, TakesAll) ask storage the same thing.
public class FurnishingRoomTests {
    private const int CubeItem = 50400001;
    private const int OtherItem = 50400002;
    private const int MaidItem = 50400003;
    private TestGameSession test = null!;

    private GameSession Start(short storageSlots = Constant.FurnishingStorageMaxSlot) {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.Register(TestGameSession.Metadata(CubeItem, slotMax: 2));
        test.Register(TestGameSession.Metadata(OtherItem));
        test.Register(TestGameSession.Metadata(MaidItem, slotMax: 1) with { Housing = new ItemMetadataHousing(0, 0, 0, default, true, 3) });
        if (storageSlots != Constant.FurnishingStorageMaxSlot) {
            typeof(FurnishingManager).GetField("storage", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(session.Item.Furnishing, new ItemCollection(storageSlots));
        }
        return session;
    }

    private StoredItem Make(GameSession session, int itemId, int amount) {
        StoredItem item = session.Field!.ItemDrop.CreateItem(itemId)!;
        item.Amount = amount;
        return item;
    }

    // A stack of 1 of an item with stack size 2: one more fits, two do not (no second stack of an item).
    [TestCase(1, true)]
    [TestCase(2, false)]
    public void RoomChecks_AskFurnishingStorage(int amount, bool fits) {
        GameSession session = Start();
        Assert.That(session.Item.Furnishing.AddCube(CubeItem), Is.Not.Zero);
        StoredItem item = Make(session, CubeItem, amount);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.CanAdd(item), Is.EqualTo(fits));
            Assert.That(session.Item.Inventory.CanAdd(item, amount), Is.EqualTo(fits));
            Assert.That(session.Item.Inventory.HasRoomFor(item), Is.EqualTo(fits));
            Assert.That(session.Item.Inventory.TakesAll([item]), Is.EqualTo(fits));
            Assert.That(session.Item.Inventory.CanAdd(new[] { item }), Is.EqualTo(fits));
        });
    }

    // Two items that each fit but not together: storage has one open slot.
    [Test]
    public void RoomChecks_CountTheItemsTogether() {
        GameSession session = Start(storageSlots: 1);
        StoredItem first = Make(session, CubeItem, 1);
        StoredItem second = Make(session, OtherItem, 1);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.HasRoomFor(first), Is.True);
            Assert.That(session.Item.Inventory.HasRoomFor(second), Is.True);
            Assert.That(session.Item.Inventory.TakesAll([first, second]), Is.False);
            Assert.That(session.Item.Inventory.CanAdd(new[] { first, second }), Is.False);
        });
    }

    // Each piece of a maid item takes a slot of its own.
    [TestCase(2, true)]
    [TestCase(3, false)]
    public void MaidItems_TakeASlotEach(int amount, bool fits) {
        GameSession session = Start(storageSlots: 2);

        Assert.That(session.Item.Inventory.HasRoomFor(Make(session, MaidItem, amount)), Is.EqualTo(fits));
    }

    // A failed item write in the middle of TakeMailed takes the pieces already stored out again: the caller keeps
    // the item (in the mail), so nothing is given twice.
    [Test]
    public void TakeMailed_TakesBackThePiecesStoredBeforeAFailedWrite() {
        GameSession session = Start();
        StoredItem maids = Make(session, MaidItem, 2);
        int writes = 0;
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Added
                                                                               && entry.Entity.GetType().Name == "Item") && ++writes == 2;

        bool taken = session.Item.Furnishing.TakeMailed(maids);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(taken, Is.False);
            Assert.That(writes, Is.EqualTo(2));
            Assert.That(session.Item.Furnishing.GetItem(MaidItem)?.Amount ?? 0, Is.Zero);
            // The row the first piece created holds nothing in the database either, before any storage save.
            using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
            Assert.That(db.GetItemGroups(test.AccountId, ItemGroup.Furnishing)[ItemGroup.Furnishing]
                .Where(row => row.Id == MaidItem).Sum(row => row.Amount), Is.Zero);
        });
    }

    // A field drop of a furnishing item whose storage stack is full is refused and stays on the ground; one with room
    // goes into storage.
    [TestCase(1, false)]
    [TestCase(0, true)]
    public void Pickup_OfAFurnishing_NeedsStorageRoom(int stored, bool taken) {
        GameSession session = Start();
        test.Register(TestGameSession.Metadata(OtherItem, slotMax: 1));
        if (stored > 0) {
            Assert.That(session.Item.Furnishing.AddCube(OtherItem), Is.Not.Zero);
        }
        FieldItem drop = session.Field!.SpawnItem(session.Player.Position, session.Player.Rotation, Make(session, OtherItem, 1), null);
        test.TakeSent();

        new ItemPickupHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(drop.ObjectId);
            writer.WriteByte(0);
        }));

        Assert.Multiple(() => {
            Assert.That(session.Field.TryGetItem(drop.ObjectId, out _), Is.EqualTo(!taken));
            Assert.That(session.Item.Furnishing.GetItem(OtherItem)?.Amount, Is.EqualTo(1));
        });
    }

    [Test]
    public void TakeMailed_StoresEveryPiece() {
        GameSession session = Start();

        Assert.That(session.Item.Furnishing.TakeMailed(Make(session, CubeItem, 2)), Is.True);
        Assert.That(session.Item.Furnishing.GetItem(CubeItem)?.Amount, Is.EqualTo(2));
    }

    // Furnishing given through the bag (a reward, a box, a mail) names its stack by sub-type 5 with the pieces it
    // took when the add notifies, as the bag's NotifyNew does: the client writes the "item obtained" line from it
    // (OnFurnishingStorage mode 5). Before, only sub-types 3 and 7 went out and the item came with no notice.
    [TestCase(true)]
    [TestCase(false)]
    public void FurnishingThroughTheBag_NotifiesLikeTheBag(bool notifyNew) {
        GameSession session = Start();
        test.TakeSent();

        Assert.That(session.Item.Inventory.Add(Make(session, CubeItem, 2), notifyNew), Is.True);
        StoredItem? stored = session.Item.Furnishing.GetItem(CubeItem);
        List<byte[]> notices = test.TakeSent()
            .Where(packet => TestGameSession.Op(packet) == SendOp.FurnishingStorage && packet[2] == 5).ToList();

        Assert.That(stored?.Amount, Is.EqualTo(2));
        if (!notifyNew) {
            Assert.That(notices, Is.Empty);
            return;
        }
        Assert.That(notices, Has.Count.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(BitConverter.ToInt64(notices[0], 3), Is.EqualTo(stored!.Uid));
            Assert.That(BitConverter.ToInt32(notices[0], 11), Is.EqualTo(2));
        });
    }

    // A mailed item with a row of its own that joins a stored stack: Add writes the item's row to owner 0 at once, so
    // the stack is written at once too. Before, it waited for the next storage save, and a crash before it lost the
    // piece (the mail row gone, the stack one short).
    [Test]
    public void Mailed_JoiningAStack_IsStoredAtOnce() {
        GameSession session = Start();
        Assert.That(session.Item.Furnishing.AddCube(CubeItem), Is.Not.Zero);
        StoredItem mailed = Mailed(session);

        Assert.That(session.Item.Inventory.Add(mailed, commit: true), Is.True);

        Assert.Multiple(() => {
            Assert.That(CubeRows().Where(row => row.Owner == test.AccountId).Sum(row => row.Amount), Is.EqualTo(2));
            Assert.That(CubeRows().Where(row => row.Owner != test.AccountId && row.Owner != 0), Is.Empty);
        });
    }

    // The stack's write fails: the piece is taken back and the add refused, so the mail keeps the item.
    [Test]
    public void Mailed_StackNotWritten_StaysInTheMail() {
        GameSession session = Start();
        Assert.That(session.Item.Furnishing.AddCube(CubeItem), Is.Not.Zero);
        StoredItem mailed = Mailed(session);

        test.FailSave = context => context.ChangeTracker.Entries().Any(entry =>
            entry.Entity is Maple2.Database.Model.Item row && row.OwnerId == test.AccountId && row.Amount == 2);
        bool added = session.Item.Inventory.Add(mailed, commit: true);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(added, Is.False);
            Assert.That(session.Item.Furnishing.GetItem(CubeItem)?.Amount, Is.EqualTo(1));
            Assert.That(CubeRows().Where(row => row.Owner == test.AccountId).Sum(row => row.Amount), Is.EqualTo(1));
            Assert.That(CubeRows().Where(row => row.Owner == MailOwner).Sum(row => row.Amount), Is.EqualTo(1));
        });
    }

    // A mailed maid item: its maid is on the stored row before the item's row leaves (the save that writes it to
    // owner 0 finds the maid keyed to the stored row), so a crash between the two writes leaves the maid on a live
    // row. Before, the row left first and the maid was moved after it.
    [Test]
    public void MailedMaid_IsOnTheStoredRowBeforeTheItemRowLeaves() {
        GameSession session = Start();
        StoredItem mailed = MailedMaid(session);
        long? keyedWhenTheRowLeft = null;
        test.FailSave = context => {
            if (context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.Entity.Id == mailed.Uid && entry.Entity.OwnerId == 0)) {
                using var look = new Maple2.Database.Context.Ms2Context(test.Options);
                keyedWhenTheRowLeft = look.Maid.AsNoTracking().Select(maid => (long?) maid.Id).FirstOrDefault();
            }
            return false;
        };

        bool taken = session.Item.Furnishing.TakeMailed(mailed);
        test.FailSave = null;

        long stored = session.Item.Furnishing.GetItem(MaidItem)!.Uid;
        Assert.Multiple(() => {
            Assert.That(taken, Is.True);
            Assert.That(keyedWhenTheRowLeft, Is.EqualTo(stored));
            Assert.That(MaidKeys(), Is.EqualTo(new[] { stored }));
        });
    }

    // The same item when the save of its row fails: the maid goes back to the item's row with it (the mail keeps
    // both), and the stored piece is taken back without deleting the maid.
    [Test]
    public void MailedMaid_NotWritten_StaysWithTheMailedItem() {
        GameSession session = Start();
        StoredItem mailed = MailedMaid(session);
        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any(entry => entry.Entity.Id == mailed.Uid && entry.Entity.OwnerId == 0);

        bool taken = session.Item.Furnishing.TakeMailed(mailed);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(taken, Is.False);
            Assert.That(session.Item.Furnishing.GetItem(MaidItem)?.Amount ?? 0, Is.Zero);
            Assert.That(MaidKeys(), Is.EqualTo(new[] { mailed.Uid }));
        });
    }

    // A one-piece maid item with a row of its own (an attachment) and a maid keyed to it.
    private StoredItem MailedMaid(GameSession session) {
        StoredItem mailed;
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            mailed = db.CreateItem(MailOwner, Make(session, MaidItem, 1))!;
        }
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Maple2.Database.Model.Maid model = new Maid {
            Uid = mailed.Uid, OwnerId = test.AccountId, ItemId = MaidItem, MaidId = 3, CreationTime = 1700000000, ExpiryTime = 1702592000,
        }!;
        context.Maid.Add(model);
        context.SaveChanges();
        return mailed;
    }

    private long[] MaidKeys() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Maid.AsNoTracking().Select(maid => maid.Id).ToArray();
    }

    private const long MailOwner = 900001;

    // A one-piece cube item with a row of its own, as an attachment has.
    private StoredItem Mailed(GameSession session) {
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        return db.CreateItem(MailOwner, Make(session, CubeItem, 1))!;
    }

    private System.Collections.Generic.List<(long Owner, int Amount)> CubeRows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return EntityFrameworkQueryableExtensions.AsNoTracking(context.Item).Where(row => row.ItemId == CubeItem).AsEnumerable()
            .Select(row => (row.OwnerId, row.Amount)).ToList();
    }
}
