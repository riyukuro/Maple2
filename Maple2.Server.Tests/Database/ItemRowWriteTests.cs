using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Database;

// A save skips an item row whose values the item object last stored (ItemSaveTests); every other write of the row
// forgets them, so the next save writes it. Without that a split merged back, or a cube's join to its storage stack
// placed again, left the row at the other write's amount: an item lost on relog, or a furnishing doubled. Each test
// changes the row behind the server after the other write, so the row shows whether the next save wrote it.
// The in-memory store (no MySQL).
public class ItemRowWriteTests {
    private const int Stackable = 50000321, CubeItem = 50000322;
    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private int? Amount(long uid) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().SingleOrDefault(row => row.Id == uid)?.Amount;
    }

    private void SetAmount(long uid, int amount) {
        using var context = new Ms2Context(test.Options);
        Maple2.Database.Model.Item row = context.Item.Single(item => item.Id == uid);
        row.Amount = amount;
        context.SaveChanges();
    }

    private bool Save(long ownerId, Item[] items, Item[]? discard = null) {
        using GameStorage.Request db = test.Storage.Context();
        return db.SaveItems(ownerId, items, discard ?? []);
    }

    // The case the rule rests on: an unchanged item is not written again (the row changed behind the server stays).
    [Test]
    public void UnchangedItem_IsNotWrittenAgain() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        Assume.That(Save(test.CharacterId, [item]), Is.True);
        SetAmount(item.Uid, 77);
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(77));
    }

    // A stack of 10 saved, 3 split off (the source row goes to 7), the 3 merged back: memory holds 10 again, the
    // values last stored; the save writes 10 all the same.
    [Test]
    public void SplitMergedBack_IsWritten() {
        Item stack = test.Store(TestGameSession.Metadata(Stackable), 10);
        Assume.That(Save(test.CharacterId, [stack]), Is.True);
        Item? piece;
        using (GameStorage.Request db = test.Storage.Context()) {
            piece = db.SplitItem(test.CharacterId, stack, 3);
        }
        Assume.That(piece, Is.Not.Null);
        Assume.That(Amount(stack.Uid), Is.EqualTo(7));

        Assert.That(Save(test.CharacterId, [stack], [piece!]), Is.True); // stack.Amount is 10 again
        Assert.Multiple(() => {
            Assert.That(Amount(stack.Uid), Is.EqualTo(10));
            Assert.That(Amount(piece!.Uid), Is.EqualTo(3), "the piece's row goes to owner 0");
        });
    }

    private static PlotInfo Info() => new(new UgcMapGroup(1, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
        new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0))) { Id = 4243, MapId = 62000000, Number = 1 };

    // A storage stack saved at 4; a placed cube goes back by a plot save and joins it (the row goes to 5); the cube
    // is placed again, so memory holds 4, the values last stored: the save writes 4 all the same.
    [Test]
    public void CubeJoinPlacedAgain_IsWritten() {
        ItemMetadata metadata = TestGameSession.Metadata(CubeItem);
        test.Register(metadata);
        Item stack;
        using (GameStorage.Request db = test.Storage.Context()) {
            stack = db.CreateItem(test.AccountId, new Item(metadata, amount: 4) { Group = ItemGroup.Furnishing })!;
        }
        Assume.That(stack, Is.Not.Null);
        Assume.That(Save(test.AccountId, [stack]), Is.True);
        PlotCube cube;
        using (GameStorage.Request db = test.Storage.Context()) {
            cube = db.CreateCube(Info(), new PlotCube(metadata, 0) { Type = PlotCube.CubeType.Default, Position = new Vector3B(1, 2, 3) })!;
        }
        Assume.That(cube, Is.Not.Null);

        using (GameStorage.Request db = test.Storage.Context()) {
            CubeReturn Join(System.Collections.Generic.IReadOnlyList<PlotCube> cubes) {
                var plan = new CubeReturn { AccountId = test.AccountId, CharacterId = test.CharacterId };
                plan.Joins.Add(new CubeReturn.Join(stack, stack.Amount + cubes.Count, 0));
                return plan;
            }
            Assume.That(db.SaveCubes(Info(), [], test.CharacterId, returns: Join), Is.Not.Null);
        }
        Assume.That(Amount(stack.Uid), Is.EqualTo(5));

        Assert.That(Save(test.AccountId, [stack]), Is.True); // placed again: stack.Amount is 4
        Assert.That(Amount(stack.Uid), Is.EqualTo(4));
    }

    // Two objects of one row (a home's cube and a copy): a save of the other one moves the row, so this one's next
    // save writes it although its own values are unchanged.
    [Test]
    public void SaveOfAnotherObject_OfTheRow_IsNotSkippedOver() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        Item copy = item.Clone();
        Assume.That(Save(test.CharacterId, [item]), Is.True);
        copy.Amount = 6;
        Assume.That(Save(test.CharacterId, [copy]), Is.True);
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(10));
    }

    // Two saves of one object that overlap: the one in a transaction ends after the other was kept, so the order the
    // row was written in is not known; neither is kept, and the next save writes the row, even with the values one of
    // them wrote.
    [Test]
    public void OverlappingSaves_KeepNothing() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        using (GameStorage.Request slow = test.Storage.Context()) {
            slow.BeginTransaction();
            item.Amount = 8;
            Assume.That(slow.SaveItems(test.CharacterId, item), Is.True);
            item.Amount = 9;
            Assume.That(Save(test.CharacterId, [item]), Is.True);
            item.Amount = 8;
            Assume.That(slow.Commit(), Is.True);
        }
        // 8, the values the slow save wrote: had it kept them, the row changed behind the server would stay.
        SetAmount(item.Uid, 77);
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(8));
    }

    // UpdateItem (a blueprint's confirmed picture) writes the item's values on the row it has: the row keeps its owner.
    [Test]
    public void UpdateItem_KeepsTheOwner() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        item.Amount = 6;
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.UpdateItem(item), Is.True);
        }
        using var context = new Ms2Context(test.Options);
        Maple2.Database.Model.Item row = context.Item.AsNoTracking().Single(r => r.Id == item.Uid);
        Assert.Multiple(() => {
            Assert.That(row.Amount, Is.EqualTo(6));
            Assert.That(row.OwnerId, Is.EqualTo(test.CharacterId));
        });
    }

    // A row's stamp only rises: a write whose clock value is older than the stamp a later write stored (a thread
    // that stalled between the two steps) leaves the stamp, which a load's clock may already have passed. Here the
    // slot is set past the clock, as the later write leaves it, and the stalled write comes after.
    [Test]
    public void StaleBump_DoesNotLowerTheStamp() {
        const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
        var slots = (long[]) typeof(GameStorage).GetField("RowWrites", statics)!.GetValue(null)!;
        long uid = 987654321;
        int index = (int) unchecked((ulong) uid * 0x9E3779B97F4A7C15UL >> 46);
        long ahead = (long) typeof(GameStorage).GetField("WriteClock", statics)!.GetValue(null)! + 1_000_000;
        long before = slots[index];
        slots[index] = ahead;
        try {
            typeof(GameStorage).GetMethod("ForgetRows", statics)!.Invoke(null, [new[] { uid }]);
            Assert.That(slots[index], Is.EqualTo(ahead));
        } finally {
            slots[index] = before; // a stamp past the clock would only stop seeds and keeps of rows in this slot
        }
    }

    // Two stacks merged by the bag's sort: the emptied one's row is deleted by the bag save, not left at owner 0
    // until the next world start; the kept stack holds both amounts.
    [Test]
    public void MergedAwayStack_RowIsDeleted() {
        ItemMetadata metadata = TestGameSession.Metadata(Stackable);
        long first = test.Store(metadata, 3).Uid, second = test.Store(metadata, 4).Uid;
        var session = test.Start();
        Item kept = session.Item.Inventory.Get(first)!;
        session.Item.Inventory.Sort(kept.Inventory, mergeStacks: true);
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Item.Inventory.Save(db);
        }
        using var context = new Ms2Context(test.Options);
        long[] rows = context.Item.AsNoTracking().Where(row => row.Id == first || row.Id == second).Select(row => row.Id).ToArray();
        Assert.Multiple(() => {
            Assert.That(rows, Has.Length.EqualTo(1), "the emptied stack's row");
            Assert.That(Amount(rows.Single()), Is.EqualTo(7));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A transaction rolled back after its save (or a commit whose answer was lost): nothing is kept.
    [Test]
    public void RolledBackSave_KeepsNothing() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginTransaction();
            item.Amount = 9;
            Assume.That(db.SaveItems(test.CharacterId, item), Is.True);
            db.Rollback();
        }
        SetAmount(item.Uid, 77);
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(9));
    }

    // A new row holds the item as its object has it: the next save of the unchanged item does not write it again. One
    // that changed is written.
    [Test]
    public void CreatedItem_IsNotWrittenAgain() {
        Item item = test.Store(TestGameSession.Metadata(Stackable), 10);
        SetAmount(item.Uid, 77);
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(77));
        item.Amount = 9;
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(9));
    }

    [Test]
    public void CreatedItems_AreNotWrittenAgain() {
        ItemMetadata metadata = TestGameSession.Metadata(Stackable);
        test.Register(metadata);
        Item[] items;
        using (GameStorage.Request db = test.Storage.Context()) {
            items = db.CreateItems(test.CharacterId, new Item(metadata, amount: 2), new Item(metadata, amount: 3))!.ToArray();
        }
        Assume.That(items, Has.Length.EqualTo(2));
        SetAmount(items[0].Uid, 77);
        SetAmount(items[1].Uid, 78);
        Assert.That(Save(test.CharacterId, items), Is.True);
        Assert.That(items.Select(item => Amount(item.Uid)), Is.EqualTo(new int?[] { 77, 78 }));
    }

    // A part dropped off a stack: the split writes its row for owner 0, so its landing (a save for owner 0) writes
    // nothing. The player who picks it up gets it written.
    [Test]
    public void SplitOffPiece_IsWrittenOnceUntilItIsPickedUp() {
        Item piece = Split(0);
        SetAmount(piece.Uid, 77);
        Assert.That(Save(0, [piece]), Is.True);
        Assert.That(Amount(piece.Uid), Is.EqualTo(77), "the landing");
        Assert.That(Save(test.CharacterId, [piece]), Is.True);
        Assert.Multiple(() => {
            Assert.That(Amount(piece.Uid), Is.EqualTo(3));
            Assert.That(Owner(piece.Uid), Is.EqualTo(test.CharacterId));
        });
    }

    // The owner of a new row is known from the start: one that has another owner since is not taken back.
    [Test]
    public void SplitOffPiece_OfAnotherOwnerSince_IsNotTaken() {
        Item piece = Split(0);
        using (var context = new Ms2Context(test.Options)) {
            context.Item.Single(row => row.Id == piece.Uid).OwnerId = 4711;
            context.SaveChanges();
        }
        Assert.That(Save(test.CharacterId, [piece]), Is.False);
        Assert.That(Owner(piece.Uid), Is.EqualTo(4711));
    }

    // A row created in a transaction is known only once that is committed.
    [TestCase(true, 77)]
    [TestCase(false, 10)]
    public void CreatedInATransaction_IsKnownAtTheCommit(bool commit, int expected) {
        ItemMetadata metadata = TestGameSession.Metadata(Stackable);
        test.Register(metadata);
        Item item;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginTransaction();
            item = db.CreateItem(test.CharacterId, new Item(metadata, amount: 10))!;
            if (commit) {
                Assume.That(db.Commit(), Is.True);
            } else {
                db.Rollback(); // the in-memory store keeps the row, as a commit does whose answer was lost
            }
        }
        SetAmount(item.Uid, 77);
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(expected));
    }

    // Created and saved with other values in one transaction: which write was the last is not worked out, so the next
    // save writes the row.
    [Test]
    public void CreatedAndSavedInOneTransaction_IsWritten() {
        ItemMetadata metadata = TestGameSession.Metadata(Stackable);
        test.Register(metadata);
        Item item;
        using (GameStorage.Request db = test.Storage.Context()) {
            db.BeginTransaction();
            item = db.CreateItem(test.CharacterId, new Item(metadata, amount: 10))!;
            item.Amount = 6;
            Assume.That(db.SaveItems(test.CharacterId, item), Is.True);
            Assume.That(db.Commit(), Is.True);
        }
        Assume.That(Amount(item.Uid), Is.EqualTo(6));
        item.Amount = 10;
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(10));
    }

    // Another save writes the new row before its creator keeps the values: the row no longer has them, so the next save
    // of the created item writes it.
    [Test]
    public void CreatedItem_WrittenByAnotherBeforeItIsKept_IsWritten() {
        ItemMetadata metadata = TestGameSession.Metadata(Stackable);
        test.Register(metadata);
        Item item;
        using (GameStorage.Request db = test.Storage.Context()) {
            var context = (Ms2Context) typeof(GameStorage.Request).GetField("Context", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(db)!;
            context.SavedChanges += (_, _) => {
                long uid = context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Single().Entity.Id;
                Assume.That(Save(test.CharacterId, [new Item(metadata, amount: 6) { Uid = uid }]), Is.True);
            };
            item = db.CreateItem(test.CharacterId, new Item(metadata, amount: 10))!;
        }
        Assume.That(Amount(item.Uid), Is.EqualTo(6));
        Assert.That(Save(test.CharacterId, [item]), Is.True);
        Assert.That(Amount(item.Uid), Is.EqualTo(10));
    }

    private Item Split(long ownerId) {
        Item stack = test.Store(TestGameSession.Metadata(Stackable), 10);
        using GameStorage.Request db = test.Storage.Context();
        return db.SplitItem(ownerId, stack, 3) ?? throw new System.InvalidOperationException("not split");
    }

    private long? Owner(long uid) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().SingleOrDefault(row => row.Id == uid)?.OwnerId;
    }
}
