using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using StoredItem = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Game.Manager;

// InventoryManager.Add binds a new bind-on-loot item before it looks for a stack, and a bound and an unbound stack never
// join. The room checks before an add say what the add then does: the bag here has one slot, with a stack of the item.
public class BindRoomTests {
    private const int Potion = 20000476;
    private TestGameSession test = null!;

    private GameSession Start(bool stackBound) {
        test = new TestGameSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabActiveSkillCount = [(short) 1, 0] });
        ItemMetadata metadata = TestGameSession.Metadata(Potion, type: 2);
        test.Store(metadata with { Limit = metadata.Limit with { TransferType = TransferType.BindOnLoot } }, amount: 5);
        GameSession session = test.Start();
        StoredItem stack = session.Item.Inventory.Find(Potion).Single();
        Assert.That(session.Item.Inventory.FreeSlots(stack.Inventory), Is.Zero);
        if (stackBound) {
            Assert.That(stack.Transfer!.Bind(session.Player.Value.Character), Is.True);
        }
        return session;
    }

    private static StoredItem Make(GameSession session, int amount) {
        StoredItem item = session.Field!.ItemDrop.CreateItem(Potion)!;
        item.Amount = amount;
        return item;
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ANewItem_FitsTheBoundStackOnly(bool stackBound) {
        GameSession session = Start(stackBound);
        StoredItem item = Make(session, 2);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.CanAdd(item), Is.EqualTo(stackBound));
            Assert.That(session.Item.Inventory.CanAdd(item, 2), Is.EqualTo(stackBound));
            Assert.That(session.Item.Inventory.HasRoomFor(item), Is.EqualTo(stackBound));
            Assert.That(session.Item.Inventory.TakesAll([item]), Is.EqualTo(stackBound));
            Assert.That(session.Item.Inventory.CanAdd(new[] { item }), Is.EqualTo(stackBound));
            Assert.That(item.Transfer?.Binding, Is.Null, "a check changes nothing on the item");
        });
        Assert.That(session.Item.Inventory.Add(item), Is.EqualTo(stackBound));
        Assert.That(session.Item.Inventory.Find(Potion).Single().Amount, Is.EqualTo(stackBound ? 7 : 5));
    }

    // The player's own item that comes back is not bound, so it fits the unbound stack: by the caller, or by the mark an
    // item mailed on its way back carries.
    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void AReturnedItem_FitsTheUnboundStackOnly(bool stackBound, bool marked) {
        GameSession session = Start(stackBound);
        StoredItem item = Make(session, 2);
        item.Transfer!.Returned = marked;

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.CanAdd(item, returned: !marked), Is.EqualTo(!stackBound));
            Assert.That(session.Item.Inventory.CanAdd(item, 2, returned: !marked), Is.EqualTo(!stackBound));
            Assert.That(session.Item.Inventory.TakesAll([item], returned: !marked), Is.EqualTo(!stackBound));
        });
        Assert.That(session.Item.Inventory.Add(item, returned: !marked), Is.EqualTo(!stackBound));
        Assert.That(session.Item.Inventory.Find(Potion).Single().Amount, Is.EqualTo(stackBound ? 5 : 7));
    }

    // A mail whose item does not fit is refused before its mesos are given; one whose item joins the stack is collected.
    [TestCase(MailType.System, true, true)]
    [TestCase(MailType.System, false, false)]
    [TestCase(MailType.BlackMarketListingCancel, true, false)]
    [TestCase(MailType.BlackMarketListingCancel, false, true)]
    public void AMail_IsCollectedWhenItsItemJoinsTheStack(MailType type, bool stackBound, bool collected) {
        GameSession session = Start(stackBound);
        long meso = session.Currency.Meso;
        long mailId;
        using (GameStorage.Request db = test.Storage.Context()) {
            // Mail ids start at 1 as the character's do; an item is owned by either.
            db.CreateMail(new Mail { ReceiverId = test.CharacterId + 1, Type = MailType.System, Title = "t", Content = "c" });
        }
        var mail = new Mail { ReceiverId = test.CharacterId, Type = type, Title = "t", Content = "c", Meso = 100 };
        using (GameStorage.Request db = test.Storage.Context()) {
            mail.Items.Add(db.CreateItem(0, Make(session, 2))!);
        }
        using (GameStorage.Request db = test.Storage.Context()) {
            mailId = db.CreateMail(mail)!.Id;
        }
        session.Mail.Notify(force: true);

        Assert.That(session.Mail.Collect(mailId), Is.EqualTo(collected ? MailError.none : MailError.s_mail_error_receiveitem_to_inven));

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meso - meso, Is.EqualTo(collected ? 100 : 0));
            Assert.That(session.Item.Inventory.Find(Potion).Single().Amount, Is.EqualTo(collected ? 7 : 5));
        });
    }

    // A moveDisable item in the storage carries the character that stored it; the bag's stack does not. A full bag takes it
    // out into that stack.
    [Test]
    public void AMoveDisableItem_LeavesTheStorageIntoTheStackOfAFullBag() {
        test = new TestGameSession();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabActiveSkillCount = [(short) 1, 0], StoreExpandMaxSlotCount = 12 });
        ItemMetadata metadata = TestGameSession.Metadata(Potion, type: 2);
        test.Store(metadata with { Property = metadata.Property with { MoveDisable = true } }, amount: 5);
        GameSession session = test.Start();
        StoredItem stack = session.Item.Inventory.Find(Potion).Single();
        session.BankOpened = true;
        var handler = new StorageInventoryHandler();
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(0);
        }));
        session.Storage!.Deposit(stack.Uid, -1, 2);
        Assert.That(session.Item.Inventory.Find(Potion).Single().Amount, Is.EqualTo(3));
        Assert.That(session.Item.Inventory.FreeSlots(stack.Inventory), Is.Zero);
        var stored = (ItemCollection) typeof(StorageManager).GetField("items",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session.Storage)!;
        StoredItem kept = stored.Single();
        Assert.That(kept.Binding?.CharacterId, Is.EqualTo(session.CharacterId));

        session.Storage.Withdraw(kept.Uid, -1, 2);

        Assert.That(session.Item.Inventory.Find(Potion).Single().Amount, Is.EqualTo(5));
        Assert.That(stored, Is.Empty);
    }
}
