using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// Stacks merged in the bag are one thing for the database: whatever writes one of them first writes all of them, so a
// server that stops right after it finds the same count at the next login (InventoryManager.SaveRows).
public class BagMergeMySqlTests : MySqlSessionTests {
    private const int StackId = 40100001, OtherId = 40100002;

    private Item into = null!, from = null!, other = null!;

    [SetUp]
    public void SetUp() {
        Login();
        into = test.Store(Stack(StackId), 60);
        from = test.Store(Stack(StackId), 30);
        other = test.Store(Stack(OtherId), 5);
        Start();
        into = session.Item.Inventory.Get(into.Uid)!;
        from = session.Item.Inventory.Get(from.Uid)!;
    }

    // withThird: a row of 40 that is not in the bag yet.
    private void Merge(string how, bool withThird = false) {
        switch (how) {
            case "move":
                Assert.That(session.Item.Inventory.Move(from.Uid, into.Slot), Is.True);
                break;
            case "sort":
                session.Item.Inventory.Sort(into.Inventory, mergeStacks: true);
                break;
        }
        Assert.That(BagCount(StackId), Is.EqualTo(90));
        Assert.That(session.Item.Inventory.Filter(item => item.Id == StackId), Has.Count.EqualTo(1), "one stack left");
        Assert.That((Row(into.Uid).Amount, Row(from.Uid).Amount), Is.EqualTo((60, 30)), "a merge alone writes nothing");
        Assert.That(StoredCount(StackId), Is.EqualTo(withThird ? 130 : 90));
    }

    private Item Left => session.Item.Inventory.Filter(item => item.Id == StackId).Single();

    [Test]
    public void AWrittenStackTakesItsMergeAlong([Values("move", "sort")] string how) {
        Merge(how);
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(session.Item.Inventory.SaveHeld(db, Left), Is.True);
        }
        Assert.That(StoredCount(StackId), Is.EqualTo(90));

        SaveAll();
        Assert.That(StoredCount(StackId), Is.EqualTo(90), "the bag's save after it changes nothing");
    }

    [Test]
    public void AStackThatLeavesTheBagHasItsMergeStored([Values("move", "sort")] string how) {
        Merge(how);
        Assert.That(session.Item.Inventory.Remove(Left.Uid, out Item? removed), Is.True);
        Assert.That(removed!.Amount, Is.EqualTo(90));
        Assert.That(StoredCount(StackId), Is.EqualTo(90), "until its new owner writes it, it is the character's, once");
    }

    [Test]
    public void APartThatLeavesTheBagHasTheMergeStored([Values("move", "sort")] string how) {
        Merge(how);
        Assert.That(session.Item.Inventory.Remove(Left.Uid, out Item? removed, 70), Is.True);
        Assert.That(removed!.Amount, Is.EqualTo(70));
        Assert.That(BagCount(StackId), Is.EqualTo(20));
        Assert.That(StoredCount(StackId), Is.EqualTo(20));
        Assert.That(Row(removed.Uid).Amount, Is.EqualTo(70));
    }

    [Test]
    public void AStackWhoseMergeIsRefusedStays([Values(-1, 70)] int amount) {
        Merge("move");
        test.FailSave = _ => true;
        Assert.That(session.Item.Inventory.Remove(into.Uid, out Item? removed, amount), Is.False);
        test.FailSave = null;
        Assert.That(removed, Is.Null);
        Assert.That(BagCount(StackId), Is.EqualTo(90));
        Assert.That(StoredCount(StackId), Is.EqualTo(90));
        SaveAll();
        Assert.That((StoredCount(StackId), Row(into.Uid).Amount), Is.EqualTo((90, 90)));
    }

    // A price of 70 out of the merged stack: stored with the merge, or neither.
    [Test]
    public void APriceTakesTheMergeAlong([Values("kept", "refused", "stopped", "answer lost")] string end) {
        Merge("move");
        if (end is "stopped" or "answer lost") {
            FailCommit(stored: end == "answer lost");
        }
        bool stored = session.TrySavePurchase(db => {
            bool written = session.Item.Inventory.SaveConsumed(db, into.Uid, 70);
            db.AfterCommit(() => session.Item.Inventory.ConsumeStored(into.Uid, 70));
            return written && end != "refused";
        });
        bool paid = end is "kept" or "answer lost";
        Assert.That(stored, Is.EqualTo(paid));
        Assert.That(BagCount(StackId), Is.EqualTo(paid ? 20 : 90));
        Assert.That(StoredCount(StackId), Is.EqualTo(paid ? 20 : 90));
        SaveAll();
        Assert.That(StoredCount(StackId), Is.EqualTo(paid ? 20 : 90));
    }

    // Two stacks used up in one store: the first stays as the store wrote it when the second takes its merge along.
    [Test]
    public void APriceOfTwoMergedStacks() {
        Merge("move");
        Item second = AddStack(80);
        AddStack(15);
        Assert.That((second.Amount, Row(second.Uid).Amount), Is.EqualTo((95, 80)), "joined in memory only");

        Assert.That(session.TrySavePurchase(db => session.Item.Inventory.SaveConsumed(db, into.Uid, 90)
                                                 && session.Item.Inventory.SaveConsumed(db, second.Uid, 5)), Is.True);
        Assert.That(StoredCount(StackId), Is.EqualTo(90));
        Assert.That(Row(into.Uid).Owner, Is.Zero);
        Assert.That(Row(second.Uid), Is.EqualTo((test.CharacterId, 90)));

        Item AddStack(int amount) {
            Item? item;
            using (GameStorage.Request db = test.Storage.Context()) {
                item = db.CreateItem(test.CharacterId, new Item(Stack(StackId) with { Limit = Stack(StackId).Limit with { TransferType = TransferType.Untradeable } }, 1, amount));
            }
            Assert.That(session.Item.Inventory.Add(item!), Is.True);
            return item!;
        }
    }

    // A pickup that joins a stack is on the ground's row (owner 0) until the bag writes it.
    [Test]
    public void APickupThatJoinsAStackIsStoredWithIt() {
        Item picked;
        using (GameStorage.Request db = test.Storage.Context()) {
            picked = db.CreateItem(test.CharacterId, new Item(Stack(StackId), 1, 25))!;
        }
        Assert.That(session.Item.Inventory.Add(picked), Is.True);
        Assert.That(BagCount(StackId), Is.EqualTo(115));

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(session.Item.Inventory.SaveHeld(db, into), Is.True);
        }
        Assert.That(StoredCount(StackId), Is.EqualTo(115));
    }

    [Test]
    public void AnotherItemsWriteLeavesTheMergeToTheBagsSave() {
        Merge("move");
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(session.Item.Inventory.SaveHeld(db, session.Item.Inventory.Get(other.Uid)!), Is.True);
        }
        Assert.That((Row(into.Uid).Amount, Row(from.Uid).Amount), Is.EqualTo((60, 30)));
        SaveAll();
        Assert.That(StoredCount(StackId), Is.EqualTo(90));
    }

    // A third stack of 40 that fills the merged one (100) and keeps the rest (30).
    private Item Third() {
        Item third;
        using (GameStorage.Request db = test.Storage.Context()) {
            third = db.CreateItem(test.CharacterId, new Item(Stack(StackId), 1, 40))!;
        }
        return third;
    }

    // Two writes with one request that has no transaction: the second takes a merge made between them along whole.
    // Before, the stack written first was left as it was then, and the 10 it had taken in since were in no row.
    [Test]
    public void ASecondWriteOfARequestTakesALaterMergeAlong() {
        Item third = Third();
        Merge("move", withThird: true);
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(session.Item.Inventory.SaveHeld(db, into), Is.True);
            Assert.That(session.Item.Inventory.Add(third), Is.True);
            Assert.That((into.Amount, BagCount(StackId)), Is.EqualTo((100, 130)));
            Assert.That(session.Item.Inventory.SaveHeld(db, Rest()), Is.True);
        }
        Assert.That(StoredCount(StackId), Is.EqualTo(130));
    }

    private Item Rest() => session.Item.Inventory.Filter(item => item.Id == StackId && item.Uid != into.Uid).Single();

    // In a transaction the first write must stay as it is (a take, memory follows at the commit), so the second write is
    // refused, and all of the store with it.
    [Test]
    public void AMergeInsideAStoreRefusesIt() {
        Item third = Third();
        Merge("move", withThird: true);
        Assert.That(session.TrySavePurchase(db => {
            bool taken = session.Item.Inventory.SaveConsumed(db, into.Uid, 10);
            db.AfterCommit(() => session.Item.Inventory.ConsumeStored(into.Uid, 10));
            // Another thread's add between the two writes.
            session.Item.Inventory.Add(third);
            return taken && session.Item.Inventory.SaveHeld(db, Rest());
        }), Is.False);
        Assert.That((BagCount(StackId), StoredCount(StackId)), Is.EqualTo((130, 130)));
        SaveAll();
        Assert.That((BagCount(StackId), StoredCount(StackId)), Is.EqualTo((130, 130)));
    }

    // A tab cleared while a merge cannot be stored: the merged stacks stay, with their rows. Before, their rows were
    // given up all the same, so the next write of one of them took the other's row from the character until the bag's save.
    [Test]
    public void AClearedTabKeepsAStackWhoseMergeIsRefused() {
        Item third = Third();
        Merge("move", withThird: true);
        test.FailSave = _ => true;
        session.Item.Inventory.Add(third);
        session.Item.Inventory.Clear(into.Inventory);
        test.FailSave = null;
        Assert.That((BagCount(StackId), BagCount(OtherId)), Is.EqualTo((130, 0)));
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(session.Item.Inventory.SaveHeld(db, Rest()), Is.True);
        }
        Assert.That(StoredCount(StackId), Is.EqualTo(130), "a stop before the bag's save");
        SaveAll();
        Assert.That((StoredCount(StackId), StoredCount(OtherId)), Is.EqualTo((130, 0)));
    }

    // A store that ended unknown gave the item to its buyer; with the bag full it is not mailed back from there.
    [Test]
    public void AnItemOfAnUnknownStoreIsNotMailedBack() {
        const long buyer = 777002;
        Assert.That(session.Item.Inventory.Remove(other.Uid, out Item? sold), Is.True);
        FailCommit(stored: true);
        session.MarkReadFault = () => throw new System.InvalidOperationException("the mark cannot be read");
        Assert.That(session.TrySavePurchase(db => db.SaveItems(buyer, sold!)), Is.False);
        session.MarkReadFault = null;
        Assert.That(session.Item.MailHeldItem(sold!, returned: true), Is.False);
        Assert.That((Row(sold!.Uid).Owner, test.Mailed(OtherId)), Is.EqualTo((buyer, 0)));
    }

    // The bag's save itself: refused, the merge still waits and the next write takes it along.
    [Test]
    public void ABagSaveThatIsNotKeptLeavesTheMergeWaiting() {
        Merge("move");
        Assert.That(session.TrySavePurchase(db => {
            session.Item.Inventory.Save(db);
            return false;
        }), Is.False);
        Assert.That((Row(into.Uid).Amount, Row(from.Uid).Amount), Is.EqualTo((60, 30)));
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(session.Item.Inventory.SaveHeld(db, into), Is.True);
        }
        Assert.That(StoredCount(StackId), Is.EqualTo(90));
    }
}
