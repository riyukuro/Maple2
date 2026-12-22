using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// StorageInventoryHandler.Handle in the order KMS2 sends its answers.
public class StorageInventoryHandlerTests {
    private TestGameSession test = null!;
    private readonly StorageInventoryHandler handler = new();
    private Item stack = null!;

    // Runs where a transaction of the test's store begins (the in-memory store logs it as ignored), on that thread.
    private Action? onBegin;

    // hooks: a store whose transaction begins run onBegin.
    private GameSession Open(long meso = 0, bool transferEvent = false, bool hooks = false) {
        test = !hooks ? new TestGameSession() : new TestGameSession(new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Log(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .LogTo(_ => onBegin?.Invoke(), [Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning])
            .Options);
        if (transferEvent) {
            test.AddEvent(20203, Maple2.Model.Enum.GameEventType.TransferItemBound, new Maple2.Model.Metadata.TransferItemBound(true));
        }
        test.SetServerTable(new Maple2.Model.Metadata.ConstantsTable(
            bagSlotTabGameCount: [48, 48], bagSlotTabSkinCount: [48, 48], bagSlotTabSummonCount: [48, 48],
            bagSlotTabMaterialCount: [48, 48], bagSlotTabMasteryCount: [48, 48], bagSlotTabLifeCount: [48, 48],
            bagSlotTabQuestCount: [48, 48], bagSlotTabGemCount: [48, 48], bagSlotTabPetCount: [48, 48],
            bagSlotTabActiveSkillCount: [48, 48], bagSlotTabCoinCount: [48, 48], bagSlotTabBadgeCount: [48, 48],
            bagSlotTabMiscCount: [48, 48], bagSlotTabLapenShardCount: [48, 48], bagSlotTabPieceCount: [48, 48],
            StoreExpandMaxSlotCount: 12));
        stack = test.Store(TestGameSession.Metadata(20000001, type: 2), amount: 5);
        GameSession session = test.Start();
        session.Currency.Meso = meso;
        test.TakeSent();
        session.BankOpened = true; // as a bank npc's talk leaves it
        Load(session);
        return session;
    }

    private void Load(GameSession session) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(12);
        writer.WriteLong(0);
    }));

    private void Delete(GameSession session, long uid) => handler.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(10);
        writer.WriteLong(uid);
    }));

    private long OtherCharacter(long accountId) {
        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        return db.CreateCharacter(new Character {
            AccountId = accountId,
            Name = Guid.NewGuid().ToString("N")[..12],
            Job = Job.Newbie,
            Mastery = new Mastery(),
            MapId = 2000023,
            ReturnMaps = new Maple2.Tools.LimitedStack<int>(3, 2000023),
        })!.Id;
    }

    // A load (12) opens the storage only after the server opened a storage window in the field (a bank npc, the home
    // bank, the bank pass, a storage cube), and never for a dead player; the opening load takes the opener, so a
    // load after the close needs a new one. A load of the open storage sends it again.
    [Test]
    public void Load_OnlyFromAWindowTheServerOpened() {
        GameSession session = Open();
        Assert.That(session.Storage, Is.Not.Null);
        Assert.That(session.BankOpened, Is.False);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));
        test.TakeSent();

        Load(session);
        Assert.That(session.Storage, Is.Null);
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.StorageInventory), Is.Empty);

        session.BankOpened = true;
        System.Reflection.FieldInfo dead = typeof(Maple2.Server.Game.Model.FieldPlayer).GetField("isDead",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        dead.SetValue(session.Player, true);
        Load(session);
        Assert.That(session.Storage, Is.Null);
        dead.SetValue(session.Player, false);

        Load(session);
        Assert.That(session.Storage, Is.Not.Null);
    }

    // A pet whose bag holds items is not stored (s_item_err_binditem): its bag's rows go with it, and another
    // character of the account took them out. A pet with an empty bag is stored.
    [TestCase(true)]
    [TestCase(false)]
    public void Deposit_PetWithItemsInItsBag_Refused(bool hasItems) {
        GameSession session = Open();
        session.Item.Inventory.Get(stack.Uid)!.Pet = new ItemPet { HasItems = hasItems };
        test.TakeSent();

        Item(session, 0, stack.Uid, stack.Amount);

        if (hasItems) {
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Is.EqualTo(new[] { Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_item_err_binditem)) }));
            Assert.That(session.Item.Inventory.Get(stack.Uid)?.Amount, Is.EqualTo(5));
            Assert.That(Stored(session).Get(stack.Uid), Is.Null);
        } else {
            Assert.That(Stored(session).Get(stack.Uid)?.Amount, Is.EqualTo(5));
        }
    }

    // The destroy request (10) is the client's only for an item a character outside the account binds (the item, a
    // gem in it, or the character that stored a moveDisable item): an unbound item, one bound to the character or
    // to another character of the account, one another character of the account stored, and a pet whose bag holds
    // items stay stored.
    [TestCase("unbound")]
    [TestCase("boundToSelf")]
    [TestCase("boundToAlt")]
    [TestCase("gemOfAlt")]
    [TestCase("storedByAlt")]
    [TestCase("petWithItems")]
    public void Delete_RefusedForAnItemTheAccountMayTakeOut(string kind) {
        GameSession session = Open();
        Item(session, 0, stack.Uid, stack.Amount);
        Item stored = Stored(session).Get(stack.Uid)!;
        long alt = OtherCharacter(session.AccountId);
        switch (kind) {
            case "boundToSelf":
                stored.Transfer = new ItemTransfer(TransferFlag.Bind, binding: new ItemBinding(session.CharacterId, "self"));
                break;
            case "boundToAlt":
                stored.Transfer = new ItemTransfer(TransferFlag.Bind, binding: new ItemBinding(alt, "alt"));
                break;
            case "gemOfAlt":
                stored.Socket = new ItemSocket(1, [new ItemGemstone(40000001, new ItemBinding(alt, "alt"), new ItemStats())]);
                break;
            case "storedByAlt":
                stored.Binding = new ItemBinding(alt, "alt");
                break;
            case "petWithItems":
                stored.Transfer = new ItemTransfer(TransferFlag.Bind, binding: new ItemBinding(alt + 100, "gone"));
                stored.Pet = new ItemPet { HasItems = true };
                break;
        }
        test.TakeSent();

        Delete(session, stack.Uid);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.StorageInventory), Is.Empty);
            Assert.That(Stored(session).Get(stack.Uid)?.Amount, Is.EqualTo(5));
        });
    }

    private void Item(GameSession session, byte command, long uid, int amount) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteLong(0);
            writer.WriteLong(uid);
            writer.WriteShort(-1);
            writer.WriteInt(amount);
        }));
    }

    private void Mesos(GameSession session, bool deposit, long amount) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(3);
            writer.WriteLong(0);
            writer.WriteBool(deposit);
            writer.WriteLong(amount);
        }));
    }

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // Reset, the expansion, the mesos, the used slots; an empty storage has no item batch.
    [Test]
    public void Load_SendsTheStorageState() {
        Open();

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(StorageInventoryPacket.Reset()),
            Hex(StorageInventoryPacket.SlotsExpanded(0)),
            Hex(StorageInventoryPacket.UpdateMesos(0)),
            Hex(StorageInventoryPacket.SlotsUsed(0)),
        }));
    }

    // A deposit: the bag's change, then the storage's add. A withdrawal: the storage's removal, then the bag's add.
    [Test]
    public void DepositAndWithdraw_Order() {
        GameSession session = Open();
        test.TakeSent();

        Item(session, 0, stack.Uid, 5);

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ItemInventory, SendOp.StorageInventory }));
        Assert.That(sent[0][2], Is.EqualTo(1)); // removed from the bag
        Assert.That(sent[1][2], Is.EqualTo(0)); // added to the storage
        Assert.That(session.Item.Inventory.Get(stack.Uid), Is.Null);

        Item(session, 1, stack.Uid, 5);

        sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.StorageInventory, SendOp.ItemInventory }));
        Assert.That(sent[0][2], Is.EqualTo(1)); // removed from the storage
        Assert.That(sent[1][2], Is.EqualTo(0)); // added to the bag
        Assert.That(session.Item.Inventory.Find(20000001).Sum(item => item.Amount), Is.EqualTo(5));
    }

    // Mesos in: the player's mesos, then the storage's. Mesos out: the storage's, then the player's.
    [Test]
    public void Mesos_Order() {
        GameSession session = Open(meso: 1000);
        test.TakeSent();

        Mesos(session, deposit: true, 400);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(CurrencyPacket.UpdateMeso(session.Player.Value.Currency)),
            Hex(StorageInventoryPacket.UpdateMesos(400)),
        }));
        Assert.That(session.Currency.Meso, Is.EqualTo(600));

        Mesos(session, deposit: false, 150);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(StorageInventoryPacket.UpdateMesos(250)),
            Hex(CurrencyPacket.UpdateMeso(session.Player.Value.Currency)),
        }));
        Assert.That(session.Currency.Meso, Is.EqualTo(750));
    }

    // The window asks again while the server still holds the storage open: the same state is sent again, with
    // what was put in.
    [Test]
    public void Load_OfAnOpenStorageSendsItAgain() {
        GameSession session = Open(meso: 1000);
        Mesos(session, deposit: true, 400);
        Item(session, 0, stack.Uid, 5);
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(0);
        }));

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Take(4).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(StorageInventoryPacket.Reset()),
            Hex(StorageInventoryPacket.SlotsExpanded(0)),
            Hex(StorageInventoryPacket.UpdateMesos(400)),
            Hex(StorageInventoryPacket.SlotsUsed(1)),
        }));
        Assert.That(sent, Has.Count.EqualTo(5));
        Assert.That(sent[4][2], Is.EqualTo(5)); // the item batch
    }

    // More mesos than the storage holds: the max money text, and nothing moves. A count below 0: the invalid text.
    [Test]
    public void MesosOverTheMax_AreRefusedWithTheirOwnText() {
        GameSession session = Open(meso: Maple2.Model.Validators.StorageRules.MaxMesos);
        Mesos(session, deposit: true, Maple2.Model.Validators.StorageRules.MaxMesos);
        session.Currency.Meso = 5;
        test.TakeSent();

        Mesos(session, deposit: true, 1);
        Mesos(session, deposit: true, -1);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_store_err_deposit_max_money)),
            Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_store_err_deposit_invalid_money)),
        }));
        Assert.That(session.Currency.Meso, Is.EqualTo(5));
    }

    // A withdrawal the bag does not take (the player is in no field) goes back into the storage.
    [Test]
    public void Withdraw_TheBagDoesNotTakeStaysStored() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 5);
        Maple2.Server.Game.Manager.Field.FieldManager? field = session.Field;
        session.Field = null;
        test.TakeSent();

        Item(session, 1, stack.Uid, 5);
        session.Field = field;

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(packet => packet[2]), Is.EqualTo(new byte[] { 1, 0 })); // removed, added again
        Item(session, 1, stack.Uid, 5);
        Assert.That(session.Item.Inventory.Find(20000001).Sum(item => item.Amount), Is.EqualTo(5));
    }

    // A moveDisable item is stored with its character, which the item block ends with; another character of the
    // account is refused with the text of the client's own refusal, the storing one takes it out without the name.
    [Test]
    public void MoveDisableItem_LeavesWithTheCharacterThatStoredIt() {
        GameSession session = Open();
        Maple2.Model.Metadata.ItemMetadata metadata = TestGameSession.Metadata(20000002, type: 2, slotMax: 1);
        metadata = metadata with { Property = metadata.Property with { MoveDisable = true } };
        Item item = test.Store(metadata);
        session.Item.Inventory.Add(item);
        test.TakeSent();

        Item(session, 0, item.Uid, 1);
        byte[] added = test.TakeSent()[^1];
        var block = new Maple2.PacketLib.Tools.ByteWriter();
        block.WriteClass<ItemBinding>(new ItemBinding(test.CharacterId, session.Player.Value.Character.Name));
        Assert.That(Convert.ToHexString(added), Does.EndWith(Convert.ToHexString(block.ToArray())));

        typeof(ItemBinding).GetProperty(nameof(ItemBinding.CharacterId))!.SetValue(item.Binding, test.CharacterId + 1);
        Item(session, 1, item.Uid, 1);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_item_err_moveDisableitem_store_out)),
        }));

        typeof(ItemBinding).GetProperty(nameof(ItemBinding.CharacterId))!.SetValue(item.Binding, test.CharacterId);
        Item(session, 1, item.Uid, 1);
        Assert.That(session.Item.Inventory.Get(item.Uid)?.Binding, Is.Null);
        Assert.That(test.Errors, Is.Empty);
    }

    // A gemless skin bound to another character leaves the storage while a TransferItemBound event runs (the
    // client's StoreSlot::vfunc_26 lets it through, storeslot.cpp:441) with the binding of the character that takes
    // it; without the event, or with a gem in it, it stays in with the bound-item refusal.
    [TestCase(true, false, true)]
    [TestCase(false, false, false)]
    [TestCase(true, true, false)]
    public void BoundSkin_LeavesWhileTheTransferEventRuns(bool transferEvent, bool gem, bool moved) {
        GameSession session = Open(transferEvent: transferEvent);
        Maple2.Model.Metadata.ItemMetadata metadata = TestGameSession.Metadata(11400002, EquipSlot.CL);
        metadata = metadata with { Property = metadata.Property with { SkinType = 1 } };
        Item item = test.Store(metadata);
        item.Transfer = new ItemTransfer(binding: new ItemBinding(test.CharacterId, "other"));
        if (gem) {
            item.Socket = new ItemSocket(1, [new ItemGemstone(40000001, null, new ItemStats())]);
        }
        session.Item.Inventory.Add(item);
        Item(session, 0, item.Uid, 1);
        typeof(ItemBinding).GetProperty(nameof(ItemBinding.CharacterId))!.SetValue(item.Transfer.Binding, test.CharacterId + 1);
        test.TakeSent();

        Item(session, 1, item.Uid, 1);
        if (!moved) {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_item_err_binditem_store_out)),
            }));
            Assert.That(session.Item.Inventory.Get(item.Uid), Is.Null);
            return;
        }
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(item.Uid)?.Transfer?.Binding?.CharacterId, Is.EqualTo(test.CharacterId));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Two characters store the same stackable moveDisable item: the copies stay on two stacks with their own
    // record, so each character takes out only its own and the other's copies stay stored.
    [Test]
    public void MoveDisableStacks_KeepTheirOwnRecord() {
        GameSession session = Open();
        Maple2.Model.Metadata.ItemMetadata metadata = TestGameSession.Metadata(20000003, type: 2, slotMax: 10);
        metadata = metadata with { Property = metadata.Property with { MoveDisable = true } };
        Item other = test.Store(metadata, amount: 3);
        Item mine = test.Store(metadata, amount: 3);
        session.Item.Inventory.Add(other);
        Item(session, 0, other.Uid, 3);
        typeof(ItemBinding).GetProperty(nameof(ItemBinding.CharacterId))!.SetValue(other.Binding, test.CharacterId + 1);
        session.Item.Inventory.Add(mine);
        test.TakeSent();

        Item(session, 0, mine.Uid, 3);

        Assert.That(other.Amount, Is.EqualTo(3));
        Assert.That(other.Binding!.CharacterId, Is.EqualTo(test.CharacterId + 1));
        Assert.That(mine.Binding!.CharacterId, Is.EqualTo(test.CharacterId));
        Item(session, 1, other.Uid, 3);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(
            Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_item_err_moveDisableitem_store_out))));
        Item(session, 1, mine.Uid, 3);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(mine.Uid)?.Amount, Is.EqualTo(3));
            Assert.That(session.Item.Inventory.Get(other.Uid), Is.Null);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A dead player's destroy request of a stored item (10) is not answered and the item stays stored; the client
    // shows its own text and never sends it.
    [Test]
    public void Delete_WhileDeadIsIgnored() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, stack.Amount);
        // The death itself needs a field's data; the flag alone is what the handler reads.
        System.Reflection.FieldInfo dead = typeof(Maple2.Server.Game.Model.FieldPlayer).GetField("isDead",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        dead.SetValue(session.Player, true);
        Assert.That(session.Player.IsDead, Is.True);
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(10);
            writer.WriteLong(stack.Uid);
        }));

        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.StorageInventory), Is.Empty);
        dead.SetValue(session.Player, false);
        test.TakeSent();
        Item(session, 1, stack.Uid, stack.Amount);
        Assert.That(session.Item.Inventory.Get(stack.Uid)?.Amount, Is.EqualTo(5));
    }

    // An expansion: the merets, then the new count of added slots and the expand effect (7, no payload); no
    // further than the constant.
    [Test]
    public void Expand_AnswersWithTheAddedSlots() {
        GameSession session = Open();
        session.Currency.Meret = 1000;
        test.TakeSent();
        void Expand() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(6);
            writer.WriteLong(0);
        }));

        Expand();
        Expand();
        Expand();

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Where(packet => TestGameSession.Op(packet) == SendOp.StorageInventory).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Hex(StorageInventoryPacket.SlotsExpanded(6)),
            Hex(StorageInventoryPacket.ExpandEffect()),
            Hex(StorageInventoryPacket.SlotsExpanded(12)),
            Hex(StorageInventoryPacket.ExpandEffect()),
            Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_store_err_expand_max)),
        }));
        Assert.That(session.Currency.Meret, Is.EqualTo(1000 - 2 * 330));
        // 7 is the command byte alone.
        Assert.That(Convert.ToHexString(StorageInventoryPacket.ExpandEffect().ToArray()[2..]), Is.EqualTo("07"));
    }

    // The destroy request of a stored item (10, the item's uid): the storage's removal, and the item is in
    // neither the storage nor the bag.
    [Test]
    public void Delete_RemovesTheStoredItem([Values("item", "gem", "storedBy")] string bind) {
        GameSession session = Open();
        Item(session, 0, stack.Uid, stack.Amount);
        // A character that no longer exists: outside the account.
        var gone = new ItemBinding(session.CharacterId + 1000, "gone");
        Item stored = Stored(session).Get(stack.Uid)!;
        if (bind == "item") {
            stored.Transfer = new ItemTransfer(TransferFlag.Bind, binding: gone);
        } else if (bind == "gem") {
            stored.Socket = new ItemSocket(1, [new ItemGemstone(40000001, gone, new ItemStats())]);
        } else {
            stored.Binding = gone;
        }
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(10);
            writer.WriteLong(stack.Uid);
        }));

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(StorageInventoryPacket.Remove(stack.Uid)) }));
            Assert.That(session.Item.Inventory.Get(stack.Uid), Is.Null);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Deposits and withdrawals of parts of a stack, each side asked for more than it has in between: the five
    // pieces are all in the bag or the storage after every step.
    [Test]
    public void PartialMoves_KeepTheCount() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 2);
        Item(session, 0, stack.Uid, 4);
        Item(session, 0, stack.Uid, 0);
        Item(session, 0, stack.Uid, -1);
        test.TakeSent();
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteLong(0);
        }));
        byte[] batch = test.TakeSent()[^1];
        long stored = BitConverter.ToInt64(batch, 3 + 8 + 2 + 4);

        Assert.That(session.Item.Inventory.Find(20000001).Sum(item => item.Amount), Is.EqualTo(3));
        Item(session, 1, stored, 3);
        Item(session, 1, stored, 1);
        Item(session, 1, stored, 0);
        Assert.That(session.Item.Inventory.Find(20000001).Sum(item => item.Amount), Is.EqualTo(4));
        Item(session, 1, stored, 1);
        Assert.That(session.Item.Inventory.Find(20000001).Sum(item => item.Amount), Is.EqualTo(5));
        Item(session, 1, stored, 1);
        Assert.That(session.Item.Inventory.Find(20000001).Sum(item => item.Amount), Is.EqualTo(5));
        Assert.That(test.Errors, Is.Empty);
    }

    private static Maple2.Server.Game.Manager.Items.ItemCollection Stored(GameSession session) =>
        (Maple2.Server.Game.Manager.Items.ItemCollection) typeof(Maple2.Server.Game.Manager.Items.StorageManager)
            .GetField("items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session.Storage)!;

    // A drag inside the storage window (StoreSlot, storeslot.cpp:362): mode 2 with the store id, the item and the slot
    // it was dropped on. The two items swap (an empty slot takes the item), in one Move answer; a slot past the
    // storage is ignored.
    [Test]
    public void Move_SwapsInsideTheStorage() {
        GameSession session = Open();
        test.Register(TestGameSession.Metadata(20000002, type: 2));
        Item other = session.Field!.ItemDrop.CreateItem(20000002)!;
        Assert.That(session.Item.Inventory.Add(other, commit: true), Is.True);
        other = session.Item.Inventory.Find(20000002).Single();
        Item(session, 0, stack.Uid, 5);
        Item(session, 0, other.Uid, 1);
        var items = Stored(session);
        (short slotA, short slotB) = (items.Get(stack.Uid)!.Slot, items.Get(other.Uid)!.Slot);
        test.TakeSent();

        void Move(long uid, short slot) => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteLong(0);
            writer.WriteLong(uid);
            writer.WriteShort(slot);
        }));

        Move(stack.Uid, slotB);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(StorageInventoryPacket.Move(other.Uid, slotA, stack.Uid, slotB)) }));
        Assert.That((items.Get(stack.Uid)!.Slot, items.Get(other.Uid)!.Slot), Is.EqualTo((slotB, slotA)));

        Move(stack.Uid, 20);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(StorageInventoryPacket.Move(0, slotB, stack.Uid, 20)) }));
        Assert.That(items.Get(stack.Uid)!.Slot, Is.EqualTo(20));

        Move(stack.Uid, short.MaxValue);
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // The window's sort button (UIObjectStoreDialog OnSort, uiobjectstoredialog.cpp:217: mode 8 and the store id): the
    // storage is sorted and sent again, a reset and the item batch.
    [Test]
    public void Sort_SendsTheStorageAgain() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 5);
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(8);
            writer.WriteLong(0);
        }));

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(Convert.ToHexString).First(), Is.EqualTo(Hex(StorageInventoryPacket.Reset())));
        Assert.That(sent.Select(Convert.ToHexString).Skip(1), Is.EqualTo(new[] { Hex(StorageInventoryPacket.Reload([Stored(session).Get(stack.Uid)!])) }));
    }

    // Close (mode 0x0f): the storage is saved and let go; the next open loads it again with what was deposited.
    [Test]
    public void Close_SavesAndTheNextOpenHasIt() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 5);
        Mesos(session, deposit: false, 0);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));
        Assert.That(session.Storage, Is.Null);

        session.BankOpened = true;
        Load(session);
        Assert.That(Stored(session).Get(stack.Uid)?.Amount, Is.EqualTo(5));
    }

    // A deposit of more mesos than the character holds, a withdrawal of more than the storage holds, and one the
    // character's wallet cannot take whole are refused with the invalid money text; nothing moves.
    [Test]
    public void Mesos_NotHeld_Refused() {
        GameSession session = Open(meso: 100);
        Mesos(session, deposit: true, 60);
        test.TakeSent();

        Mesos(session, deposit: true, 41);
        Mesos(session, deposit: false, 61);
        List<byte[]> refused = test.TakeSent();
        session.Currency.Meso = Maple2.Model.Metadata.Constant.MaxMeso;
        test.TakeSent();
        Mesos(session, deposit: false, 60);
        refused.AddRange(test.TakeSent());

        string invalid = Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_store_err_deposit_invalid_money));
        Assert.That(refused.Select(Convert.ToHexString), Is.EqualTo(new[] { invalid, invalid, invalid }));
        Mesos(session, deposit: true, 0);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Has.None.EqualTo(Hex(StorageInventoryPacket.UpdateMesos(0))));
    }

    private int InBag(GameSession session) => session.Item.Inventory.Find(20000001).Sum(item => item.Amount);
    private static int InStorage(GameSession session) => Stored(session).Where(item => item.Id == 20000001).Sum(item => item.Amount);

    // Item rows of the stack's id, as stored: (owner, amount).
    private List<(long Owner, int Amount)> Rows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.Item).Where(row => row.ItemId == 20000001).AsEnumerable()
            .Select(row => (row.OwnerId, row.Amount)).ToList();
    }

    // A deposit and a withdrawal each sent twice: the item is moved once, the second finds nothing to move (refused
    // as an invalid count), and the five are in one place.
    [Test]
    public void DepositAndWithdraw_Twice_MoveOnce() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 5);
        test.TakeSent();
        Item(session, 0, stack.Uid, 5);
        string invalid = Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_item_err_invalid_count));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { invalid }));
        Assert.That((InBag(session), InStorage(session)), Is.EqualTo((0, 5)));

        Item(session, 1, stack.Uid, 5);
        test.TakeSent();
        Item(session, 1, stack.Uid, 5);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { invalid }));
        Assert.That((InBag(session), InStorage(session)), Is.EqualTo((5, 0)));
    }

    // The rest of a stack deposited onto its part already stored: the bag's stack is used up in the storage's, and its
    // row goes to owner 0 with the stack's new amount at once. Before, the row stayed the character's, so the next
    // login loaded the two into the bag again while the storage held all five.
    [Test]
    public void Deposit_UsedUpInAStoredStack_LeavesNoRowWithTheCharacter() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 3);
        Item(session, 0, stack.Uid, 2);
        Assert.That((InBag(session), InStorage(session)), Is.EqualTo((0, 5)));

        Assert.Multiple(() => {
            Assert.That(Rows().Where(row => row.Owner == test.CharacterId), Is.Empty, "nothing is left with the character");
            Assert.That(Rows().Where(row => row.Owner == test.AccountId).Sum(row => row.Amount), Is.EqualTo(5));
            Assert.That(test.Errors, Is.Empty);
        });

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));
        Assert.That(Rows().Where(row => row.Owner != 0).Sum(row => row.Amount), Is.EqualTo(5));
    }

    // A deposit is stored at once in every case, so a stop before the storage is closed (no close save) loses
    // nothing and doubles nothing: the rows a login loads hold the deposited part in the storage (the account's) and
    // the rest in the bag. Before, a part split off a stack waited at owner 0 for the close, and a session save in
    // between had already stored the bag without it.
    [TestCase(3)]
    [TestCase(5)]
    public void Deposit_StoredBeforeTheClose(int amount) {
        GameSession session = Open();

        Item(session, 0, stack.Uid, amount);

        Assert.Multiple(() => {
            Assert.That(Rows().Where(row => row.Owner == test.AccountId).Sum(row => row.Amount), Is.EqualTo(amount));
            Assert.That(Rows().Where(row => row.Owner == test.CharacterId).Sum(row => row.Amount), Is.EqualTo(5 - amount));
            Assert.That(Rows().Where(row => row.Owner != 0).Sum(row => row.Amount), Is.EqualTo(5));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A deposit that takes a slot, whose write fails: it leaves the storage again and returns to the bag.
    [Test]
    public void Deposit_PlacedNotStored_ReturnsToTheBag() {
        GameSession session = Open();
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry =>
            entry.Entity is Maple2.Database.Model.Item item && item.OwnerId == test.AccountId && entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified);

        Item(session, 0, stack.Uid, 5);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((InBag(session), InStorage(session)), Is.EqualTo((5, 0)));
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Does.Contain(Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_store_err_code))));
        });
    }

    // The same deposit when the save fails: the storage's stack is put back and the two return to the bag.
    [Test]
    public void Deposit_UsedUpNotStored_ReturnsToTheBag() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 3);
        test.FailSave = context => context.ChangeTracker.Entries().Any(entry => entry.Entity is Maple2.Database.Model.Item item && item.OwnerId == 0);

        Item(session, 0, stack.Uid, 2);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((InBag(session), InStorage(session)), Is.EqualTo((2, 3)));
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Does.Contain(Hex(StorageInventoryPacket.Error(Maple2.Model.Error.StorageInventoryError.s_store_err_code))));
        });
    }

    // A split deposit whose store fails, and every write after it too (only the split's own insert is let through):
    // the piece goes back to the bag in memory, and the next bag save leaves the five with the character and none
    // with the account. Before, the return's failed writes left the piece's row the account's, and the bag save
    // wrote the stack's whole amount next to it.
    [Test]
    public void Deposit_SplitNotStoredNorReturned_EndsInTheBag() {
        GameSession session = Open();
        test.FailSave = context => !context.ChangeTracker.Entries().Any(entry =>
            entry.Entity is Maple2.Database.Model.Item && entry.State == Microsoft.EntityFrameworkCore.EntityState.Added);

        Item(session, 0, stack.Uid, 2);
        test.FailSave = null;
        Assert.That(InBag(session), Is.EqualTo(5));
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            session.Item.Inventory.Save(db);
        }

        Assert.Multiple(() => {
            Assert.That(Rows().Where(row => row.Owner == test.AccountId), Is.Empty, "nothing is left with the account");
            Assert.That(Rows().Where(row => row.Owner == test.CharacterId).Sum(row => row.Amount), Is.EqualTo(5));
        });
    }

    // A withdrawal used up in a bag stack: the storage's row is not left with the account.
    [Test]
    public void Withdraw_UsedUpInABagStack_LeavesNoRowWithTheAccount() {
        GameSession session = Open();
        Item(session, 0, stack.Uid, 3);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));
        session.BankOpened = true;
        Load(session);
        long stored = Stored(session).Single().Uid;

        Item(session, 1, stored, 3);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));

        Assert.Multiple(() => {
            Assert.That(InBag(session), Is.EqualTo(5));
            Assert.That(Rows().Where(row => row.Owner == test.AccountId), Is.Empty, "nothing is left with the account");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Two deposits of mesos that together exceed the wallet, and two withdrawals that together exceed the storage:
    // the first of each is kept and the second refused; wallet and storage add up to the start.
    [Test]
    public void Mesos_Twice_SecondRefused() {
        GameSession session = Open(meso: 100);
        Mesos(session, deposit: true, 70);
        Mesos(session, deposit: true, 70);
        Assert.That(session.Currency.Meso, Is.EqualTo(30));

        Mesos(session, deposit: false, 50);
        Mesos(session, deposit: false, 50);
        Assert.That(session.Currency.Meso, Is.EqualTo(80));
        test.TakeSent();
        Mesos(session, deposit: false, 20);
        Assert.That(session.Currency.Meso, Is.EqualTo(100));
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Contain(Hex(StorageInventoryPacket.UpdateMesos(0))));
    }

    private long StoredOwner(long uid) {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.AsNoTracking().Single(row => row.Id == uid).OwnerId;
    }

    private void SetStoredOwner(long uid, long owner) {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        context.Item.Single(row => row.Id == uid).OwnerId = owner;
        context.SaveChanges();
    }

    private static void MoveSave(TestGameSession test, GameSession session, bool stored = true) {
        // The test session skips the save before a move; this test makes the one the move runs.
        test.SavingConfig(session);
        typeof(GameSession).GetField("preMigrationSaved", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(session, false);
        Assert.That(session.MigrationSave(), Is.EqualTo(stored));
    }

    private long StoredMesos(GameSession session) {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.ItemStorage.AsNoTracking().Single(row => row.AccountId == session.AccountId).Meso;
    }

    private void SetStoredMesos(GameSession session, long mesos) {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        context.ItemStorage.Single(row => row.AccountId == session.AccountId).Meso = mesos;
        context.SaveChanges();
    }

    // The save before a move (a channel change, a move to another server, a quit to the character list) stores an
    // open storage before it gives the account lock back: the deposit is the storage's when the next server loads.
    // The close at LeaveField, after the move, writes nothing more: the next server owns the rows from its load (here
    // the next session took the item and the mesos out again). Before, the storage was stored only at that close,
    // with no lock, so the write could land after the next server's load: the storage mesos it wrote whole undid a
    // withdrawal the next session had stored (the mesos in its wallet and back in the storage).
    [Test]
    public void MigrationSave_StoresTheStorage_AndTheCloseAfterItWritesNothing() {
        GameSession session = Open(meso: 1000);
        Item(session, 0, stack.Uid, 5);
        Mesos(session, deposit: true, 400);

        MoveSave(test, session);
        Assert.That(StoredOwner(stack.Uid), Is.EqualTo(session.AccountId));
        SetStoredOwner(stack.Uid, session.CharacterId);
        SetStoredMesos(session, 0);

        session.Storage!.Dispose();

        Assert.Multiple(() => {
            Assert.That(session.Storage, Is.Null);
            Assert.That(StoredOwner(stack.Uid), Is.EqualTo(session.CharacterId));
            Assert.That(StoredMesos(session), Is.Zero);
        });
    }

    // A move refused after its save: the session plays on here, and the storage's close stores it again.
    [Test]
    public void ARefusedMove_StoresTheStorageAtItsClose() {
        GameSession session = Open();
        MoveSave(test, session);
        session.MigrationRefused();
        Item(session, 0, stack.Uid, 5);

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));

        Assert.That(StoredOwner(stack.Uid), Is.EqualTo(session.AccountId));
    }

    // The account lock is held elsewhere (another server claimed the account): the save before the move is refused,
    // and the open storage is not written either (it is written in the save, after the lock is taken). Before, the
    // storage was written ahead of the save, so its mesos overwrote what the other server had stored.
    [Test]
    public void AHeldAccountLock_WritesNoStorage() {
        GameSession session = Open(meso: 1000);
        Mesos(session, deposit: true, 400);
        SetStoredMesos(session, 0);
        test.World.LockError = "held";

        MoveSave(test, session, stored: false);

        Assert.That(StoredMesos(session), Is.Zero);
    }

    // Another entry of the account claimed it (a relog whose kick did not wait for this session's end): the storage's
    // close writes nothing. Before, its write took no check, and the storage mesos it wrote whole undid what the
    // next session had stored.
    [Test]
    public void TheCloseAfterAnotherEntryClaimedTheAccount_WritesNothing() {
        GameSession session = Open(meso: 1000);
        Mesos(session, deposit: true, 400);
        SetStoredMesos(session, 0);
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            db.ClaimSession(session.AccountId);
        }

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));

        Assert.That(session.Storage, Is.Null);
        Assert.That(StoredMesos(session), Is.Zero);
    }

    // The close's write takes the account row before the bag lock, as the session's save does (its generation check
    // first, then the components under the bag lock). Before, the close held the bag lock when it began, the reverse
    // order: a close beside a save on the field thread could wait on each other until the database's lock timeout.
    [Test]
    public void TheClosesWrite_BeginsOutsideTheBagLock() {
        GameSession session = Open(hooks: true);
        bool? bagHeld = null;
        onBegin = () => bagHeld ??= System.Threading.Monitor.IsEntered(session.Item);

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(15)));

        Assert.That(bagHeld, Is.False);
    }

    // A close's write that throws where it begins (a lock wait that timed out, a dropped connection): the close goes on,
    // the storage is let go, and nothing is thrown at the close (at LeaveField, a throw skipped the rest of it and the
    // last save). Logged.
    [Test]
    public void AClosesWriteThatThrows_StillClosesTheStorage() {
        GameSession session = Open(hooks: true);
        onBegin = () => throw new InvalidOperationException("lock wait timeout");

        Assert.DoesNotThrow(() => session.Storage!.Dispose());

        onBegin = null;
        Assert.That(session.Storage, Is.Null);
        Assert.That(test.Errors, Has.Some.Contains("not stored: the write threw"));
    }

    // A stack, or a part of one, that goes to the bank and back is the item it was, for every transfer rule, and one
    // stack again. A bind-on-loot item came out bound, and beside the stack it was split from.
    [Test, Combinatorial]
    public void DepositAndWithdraw_ChangeNothingOnTheItem([Values] TransferType type, [Values(5, 2)] int amount) {
        GameSession session = Open();
        Maple2.Model.Metadata.ItemMetadata metadata = TestGameSession.Metadata(20000003, type: 2);
        Item item = test.Store(metadata with { Limit = metadata.Limit with { TransferType = type } }, amount: 5);
        session.Item.Inventory.Add(item, returned: true);
        test.TakeSent();
        string Rows() => string.Join(", ", session.Item.Inventory.Find(20000003)
            .Select(row => $"x{row.Amount} {row.Transfer?.Flag} {row.Transfer?.RemainTrades} {row.Transfer?.Binding?.CharacterId}"));
        string before = Rows();
        Assert.That(item.Transfer?.Binding, Is.Null, "the stack starts unbound");

        Item(session, 0, item.Uid, amount);
        Assert.That(session.Item.Inventory.Find(20000003).Sum(row => row.Amount), Is.EqualTo(5 - amount));
        byte[] stored = test.TakeSent().Last(packet => TestGameSession.Op(packet) == SendOp.StorageInventory && packet[2] == 0);
        Item(session, 1, StoredUid(session), amount);

        Assert.That(stored, Is.Not.Empty);
        Assert.That(Rows(), Is.EqualTo(before));
        Assert.That(test.Errors, Is.Empty);
    }

    private static long StoredUid(GameSession session) {
        var items = (Maple2.Server.Game.Manager.Items.ItemCollection) typeof(Maple2.Server.Game.Manager.Items.StorageManager)
            .GetField("items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(session.Storage)!;
        return items.Single().Uid;
    }
}
