using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The pet bag's load, the lapenshard upgrade and the closet's equip and reset, as KMS2 answers them.
public class PetLapenshardWardrobeHandlerTests {
    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());

    // The bag request of a summoned pet: the reset alone for an empty bag, the reset then the list otherwise.
    [Test]
    public void PetBag_LoadSendsTheResetThenTheItems() {
        Assert.That(PetManager.LoadInventoryPackets([]).Select(Hex), Is.EqualTo(new[] { Hex(PetInventoryPacket.Reset()) }));

        var potion = new Item(TestGameSession.Metadata(20000001, type: 2), amount: 3) { Uid = 77 };
        Assert.That(PetManager.LoadInventoryPackets([potion]).Select(Hex), Is.EqualTo(new[] {
            Hex(PetInventoryPacket.Reset()),
            Hex(PetInventoryPacket.Load([potion])),
        }));
    }

    private const int ShardId = 41000001;
    private const int NextShardId = 41000002;

    // A bag lapenshard upgraded with pieces of its own stack: the fodder and the lapenshard itself leave the stack in
    // one update, with the ingredients and the meso; the new item enters the bag and the answer, the last packet,
    // carries uid 0.
    [Test]
    public void LapenshardUpgrade_TakesFodderMesoIngredientsAndTheShard() {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        Item crystals = test.Store(crystalData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        }));

        List<byte[]> sent = test.TakeSent();
        string[] packets = sent.Select(Convert.ToHexString).ToArray();
        Assert.That(packets.Count(packet => packet == Hex(ItemInventoryPacket.UpdateAmount(shards.Uid, 4))), Is.EqualTo(1));
        Assert.That(packets, Does.Not.Contain(Hex(ItemInventoryPacket.UpdateAmount(shards.Uid, 5))));
        Assert.That(packets.Count(packet => packet == Hex(ItemInventoryPacket.UpdateAmount(crystals.Uid, 30))), Is.EqualTo(1));
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.Meso), Is.EqualTo(1));
        Assert.That(Convert.ToHexString(sent[^1]), Is.EqualTo(Hex(LapenshardPacket.Upgrade(0, ShardId, (LapenshardSlot) 0))));
        Assert.That(session.Currency.Meso, Is.EqualTo(4000));
        Assert.That(session.Item.Inventory.Find(NextShardId).Sum(item => item.Amount), Is.EqualTo(1));
    }

    // The same upgrade with no session save after it (a crash): the rows hold 4 lapenshards, the upgraded one and 30
    // crystals, all from one store; the next bag save changes nothing.
    [Test]
    public void LapenshardUpgrade_IsStoredAtOnceWithItsPrice() {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        test.Store(crystalData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        }));
        Assert.That(session.Item.Inventory.Find(NextShardId).Sum(item => item.Amount), Is.EqualTo(1));
        int Held(int itemId) {
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            return Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.Item)
                .Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount);
        }
        var stored = (Held(ShardId), Held(NextShardId), Held(40100001));
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            session.Item.Inventory.Save(db);
        }

        Assert.Multiple(() => {
            Assert.That(stored, Is.EqualTo((4, 1, 30)), "no save: the upgrade");
            Assert.That((Held(ShardId), Held(NextShardId), Held(40100001)), Is.EqualTo((4, 1, 30)), "saved: as before the save");
        });
    }

    // A full lapenshard tab (one slot, the 9-stack): the upgraded lapenshard is mailed, and the mail is stored with
    // the bag in one save. With no session save after it (a crash) the rows hold the price taken (4 left, 30
    // crystals) next to the mailed one; before, the mail was written alone and the crash gave back the price too.
    [Test]
    public void LapenshardUpgrade_AFullTabMailsTheResultWithThePrice() {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        test.Store(crystalData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabLapenShardCount = [1, 0] });
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        }));

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        int Held(int itemId) => Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.Item)
            .Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount);
        long[] mails = context.Mail.Where(mail => mail.ReceiverId == test.CharacterId).Select(mail => mail.Id).ToArray();
        int mailed = Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.Item)
            .Where(row => row.ItemId == NextShardId && mails.Contains(row.OwnerId)).AsEnumerable().Sum(row => row.Amount);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(NextShardId).Sum(item => item.Amount), Is.EqualTo(0));
            Assert.That((Held(ShardId), mailed, Held(40100001)), Is.EqualTo((4, 1, 30)));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Two rows naming one tag need their sum: 30 crystals cover each 20 alone but not both, so the fusion is
    // refused with the fodder, the meso and the crystals untouched (a check per row let the fodder and the meso
    // go before Consume failed on the second row).
    [Test]
    public void LapenshardUpgrade_RowsOfOneTagNeedTheirSum() {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        Item crystals = test.Store(crystalData, amount: 30);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [
                new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20),
                new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20),
            ], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;

        Assert.DoesNotThrow(() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        })));

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(shards.Uid)?.Amount, Is.EqualTo(9));
            Assert.That(session.Item.Inventory.Get(crystals.Uid)?.Amount, Is.EqualTo(30));
            Assert.That(session.Currency.Meso, Is.EqualTo(5000));
            Assert.That(session.Item.Inventory.Find(NextShardId), Is.Empty);
        });
    }

    // A running SaleLapenshardUpgradeRGB event lowers the crystal counts by the highest rate (the counts the
    // dialog checks and shows); another ingredient and the meso keep theirs, and an ended event is left out.
    // The global client has no sale of this upgrade: Global/ItemRuleTests.
    [KmsClientOnly]
    [TestCase(0, false, 30, 40)]
    [TestCase(3000, false, 36, 40)]
    [TestCase(9999, false, 49, 40)]
    [TestCase(3000, true, 33, 40)] // the ended 3000 is left out; the running 1500 counts
    public void LapenshardUpgrade_SaleLowersTheCrystals(int rate, bool over, int crystalsLeft, int dustLeft) {
        var test = new TestGameSession();
        if (rate > 0) {
            test.AddEvent(7300, GameEventType.SaleLapenshardUpgradeRGB, new EventRate(rate),
                over ? DateTime.Now.AddDays(-9) : null, over ? DateTime.Now.AddDays(-2) : null);
            test.AddEvent(7301, GameEventType.SaleLapenshardUpgradeRGB, new EventRate(rate / 2));
        }
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        ItemMetadata dustData = TestGameSession.Metadata(40300001, type: 2);
        dustData = dustData with { Property = dustData.Property with { Tag = ItemTag.DustBlue } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        Item crystals = test.Store(crystalData, amount: 50);
        Item dust = test.Store(dustData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [
                new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20),
                new LapenshardUpgradeTable.Ingredient(ItemTag.DustBlue, 10),
            ], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        }));

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(crystals.Uid)?.Amount, Is.EqualTo(crystalsLeft));
            Assert.That(session.Item.Inventory.Get(dust.Uid)?.Amount, Is.EqualTo(dustLeft));
            Assert.That(session.Currency.Meso, Is.EqualTo(4000));
            Assert.That(session.Item.Inventory.Find(NextShardId).Sum(item => item.Amount), Is.EqualTo(1));
        });
    }

    [TestCase(ItemTag.RedCrystal, 20, 0, 20)]
    [TestCase(ItemTag.GreenCrystal, 20, 3000, 14)]
    [TestCase(ItemTag.BlueCrystal, 7, 3000, 4)]
    [TestCase(ItemTag.BlueCrystal, 3, 9000, 1)]
    [TestCase(ItemTag.BlueCrystal, 3, 20000, 1)]
    [TestCase(ItemTag.DustBlue, 20, 5000, 20)]
    public void LapenshardSale_CrystalCounts(ItemTag tag, int amount, int rate, int expected) {
        Assert.That(LapenshardRules.SaleIngredientAmount(tag, amount, rate), Is.EqualTo(expected));
    }

    // A spend on another thread while the fodder leaves: the meso was held before, so the fusion is done and only
    // what was left could go. Before, the meso was taken after the fodder; that take threw on the short balance and
    // the fodder was gone with no fusion.
    [Test]
    public void LapenshardUpgrade_ASpendWhileTheFodderLeavesCannotSkipTheMeso() {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        test.Store(crystalData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 1500;
        test.TakeSent();
        long spent = -1;
        test.OnSend = packet => {
            if (spent >= 0 || TestGameSession.Op(packet) != SendOp.ItemInventory) {
                return;
            }
            long left = session.Currency.Meso;
            spent = session.Currency.TryTakeMeso(left, notify: false) ? left : 0;
        };

        Assert.DoesNotThrow(() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        })));

        Assert.That(spent, Is.EqualTo(500));
        Assert.That(session.Currency.Meso, Is.Zero);
        Assert.That(session.Item.Inventory.Find(NextShardId).Sum(item => item.Amount), Is.EqualTo(1));
    }

    // A fusion counts one try and one success (21100057, 21100059); a refused one counts nothing.
    [TestCase(20, 1L)]
    [TestCase(10, null)]
    public void LapenshardUpgrade_CountsTheTryAndTheSuccess(int crystalsOwned, long? counted) {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        test.Store(crystalData, amount: crystalsOwned);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        test.AddAchievement(
            TestGameSession.Trophy(21100057, ConditionType.lapenshard_upgrade_try, [1, 50]),
            TestGameSession.Trophy(21100059, ConditionType.lapenshard_upgrade_success, [5, 25]));

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        }));

        Assert.That(test.TrophyCounter(21100057), Is.EqualTo(counted));
        Assert.That(test.TrophyCounter(21100059), Is.EqualTo(counted));
    }

    // Too few ingredients: nothing is taken, and the answer is a failed upgrade.
    [Test]
    public void LapenshardUpgrade_WithoutIngredientsTakesNothing() {
        var test = new TestGameSession();
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 9);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(shards.Uid);
            writer.WriteInt(4);
        }));

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(LapenshardPacket.Upgrade(0, ShardId, (LapenshardSlot) 0, success: false)) }));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(session.Item.Inventory.Get(shards.Uid)?.Amount, Is.EqualTo(9));
    }

    // A locked fodder stack (or one still unlocking) is not taken: the fusion is refused (answered as failed) and
    // nothing is paid.
    [TestCase(false)]
    [TestCase(true)]
    public void LapenshardUpgrade_ALockedFodderTakesNothing(bool unlocking) {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shard = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 1);
        Item fodder = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 4);
        Item crystals = test.Store(crystalData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        Item held = session.Item.Inventory.Get(fodder.Uid)!;
        if (unlocking) {
            held.UnlockTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        } else {
            held.IsLocked = true;
        }
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteLong(shard.Uid);
            writer.WriteInt(ShardId);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteLong(fodder.Uid);
            writer.WriteInt(4);
        }));

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(LapenshardPacket.Upgrade(0, ShardId, (LapenshardSlot) 0, success: false)) }));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(session.Item.Inventory.Get(fodder.Uid)?.Amount, Is.EqualTo(4));
        Assert.That(session.Item.Inventory.Get(shard.Uid)?.Id, Is.EqualTo(ShardId));
        Assert.That(session.Item.Inventory.Get(crystals.Uid)?.Amount, Is.EqualTo(50));
    }

    internal static Wardrobe Closet(GameSession session, int type, params (Item Item, EquipSlot Slot)[] items) {
        var wardrobe = new Wardrobe(type, "tab");
        foreach ((Item item, EquipSlot slot) in items) {
            wardrobe.Equips[slot] = new Wardrobe.Equip(item.Uid, item.Id, slot, item.Rarity);
        }
        typeof(ConfigManager).GetField("wardrobes", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Config, new List<Wardrobe> { wardrobe });
        return wardrobe;
    }

    internal static void ClosetRequest(GameSession session, byte command, bool layer) {
        new WardrobeHandler { BanWordStorage = null! }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteInt(0);
            if (layer) {
                writer.WriteInt(0);
            }
        }));
    }

    // Notice 4 with flags 5 (chat line and alert) and the closet's success string.
    private const string Success = "0405000101000000250D000000000000";

    // KMS2 sends ItemPutOn before the bag remove for a closet item.
    [KmsClientOnly]
    [Test]
    public void ClosetEquip_EndsWithTheSuccessNotice() {
        var test = new TestGameSession();
        Item cap = test.Store(TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1));
        GameSession session = test.Start();
        Closet(session, 0, (cap, EquipSlot.CP));
        test.TakeSent();

        ClosetRequest(session, 1, layer: true);

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ItemPutOn, SendOp.ItemInventory, SendOp.Notice }));
        Assert.That(Convert.ToHexString(sent[1]), Is.EqualTo(Hex(ItemInventoryPacket.Remove(cap.Uid))));
        Assert.That(Convert.ToHexString(sent[^1])[4..], Is.EqualTo(Success));
        Assert.That(session.Item.Equips.Get(cap.Uid), Is.Not.Null);
        Assert.That(session.Item.Inventory.Get(cap.Uid), Is.Null);
    }

    // A closet item that takes a worn item's place keeps the plain equip's order: its bag slot is freed first.
    [Test]
    public void ClosetEquip_OverAWornItemRemovesFirst() {
        var test = new TestGameSession();
        Item worn = test.Store(TestGameSession.Metadata(11300002, EquipSlot.CP, slotMax: 1), group: ItemGroup.Gear, slot: EquipSlot.CP);
        Item cap = test.Store(TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1));
        GameSession session = test.Start();
        Closet(session, 0, (cap, EquipSlot.CP));
        test.TakeSent();

        ClosetRequest(session, 1, layer: true);

        List<byte[]> sent = test.TakeSent();
        Assert.That(Convert.ToHexString(sent[0]), Is.EqualTo(Hex(ItemInventoryPacket.Remove(cap.Uid))));
        Assert.That(TestGameSession.Op(sent[^2]), Is.EqualTo(SendOp.ItemPutOn));
        Assert.That(session.Item.Equips.Get(cap.Uid), Is.Not.Null);
        Assert.That(session.Item.Inventory.Get(worn.Uid), Is.Not.Null);
    }

    // Every item already worn: the notice alone, no "do not have" box.
    [KmsClientOnly]
    [Test]
    public void ClosetEquip_OfWornItemsSendsTheNoticeAlone() {
        var test = new TestGameSession();
        Item cap = test.Store(TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1), group: ItemGroup.Gear, slot: EquipSlot.CP);
        GameSession session = test.Start();
        Closet(session, 0, (cap, EquipSlot.CP));
        test.TakeSent();

        ClosetRequest(session, 1, layer: true);

        Assert.That(test.TakeSent().Select(packet => Convert.ToHexString(packet)[4..]), Is.EqualTo(new[] { Success }));
    }

    [KmsClientOnly]
    [Test]
    public void ClosetEquip_OfAnItemThatIsGoneSaysSo() {
        var test = new TestGameSession();
        Item cap = test.Store(TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1));
        GameSession session = test.Start();
        Closet(session, 0, (cap, EquipSlot.CP));
        Assert.That(session.Item.Inventory.Remove(cap.Uid, out _), Is.True);
        test.TakeSent();

        ClosetRequest(session, 1, layer: true);

        Assert.That(test.TakeSent().Select(packet => Convert.ToHexString(packet)[4..]), Is.EqualTo(new[] { "0405000101000000260D000000000000" }));
    }

    // Closet off: the closet dialog does not open (uiclosetdialog.cpp:602), so a reset changes nothing.
    [Test]
    public void ClosetOff_KeepsTheTab() {
        var test = new TestGameSession();
        Item cap = test.Store(TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1));
        GameSession session = test.Start();
        Wardrobe wardrobe = Closet(session, 1, (cap, EquipSlot.CP));
        test.SetFeaturesOff(WardrobeHandler.Feature);
        test.TakeSent();

        ClosetRequest(session, 2, layer: false);

        Assert.That(wardrobe.Type, Is.EqualTo(1));
        Assert.That(wardrobe.Equips, Has.Count.EqualTo(1));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    // A cleared tab goes back to type 0.
    [Test]
    public void ClosetReset_SendsTypeZero() {
        var test = new TestGameSession();
        Item cap = test.Store(TestGameSession.Metadata(11300001, EquipSlot.CP, slotMax: 1));
        GameSession session = test.Start();
        Wardrobe wardrobe = Closet(session, 1, (cap, EquipSlot.CP));
        test.TakeSent();

        ClosetRequest(session, 2, layer: false);

        Assert.That(wardrobe.Type, Is.EqualTo(0));
        Assert.That(wardrobe.Equips, Is.Empty);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(WardrobePacket.Load(0, wardrobe)) }));
    }

    // Two upgrade requests with what one upgrade needs: the second finds the lapenshard gone, takes nothing and is
    // answered as failed.
    [Test]
    public void LapenshardUpgrade_TwiceWithOneSetPaysOnce() {
        var test = new TestGameSession();
        ItemMetadata crystalData = TestGameSession.Metadata(40100001, type: 2);
        crystalData = crystalData with { Property = crystalData.Property with { Tag = ItemTag.RedCrystal } };
        Item shards = test.Store(TestGameSession.Metadata(ShardId, type: 21), amount: 5);
        Item crystals = test.Store(crystalData, amount: 50);
        test.Register(TestGameSession.Metadata(NextShardId, type: 21));
        test.SetTable(new LapenshardUpgradeTable(new Dictionary<int, LapenshardUpgradeTable.Entry> {
            [ShardId] = new(1, 1, NextShardId, 4, [new LapenshardUpgradeTable.Ingredient(ItemTag.RedCrystal, 20)], 1000),
        }));
        GameSession session = test.Start();
        var handler = new LapenshardHandler { TableMetadata = test.TableMetadata, ItemMetadata = session.ItemMetadata };
        session.Currency.Meso = 5000;
        void Upgrade() {
            handler.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(5);
                writer.WriteLong(shards.Uid);
                writer.WriteInt(ShardId);
                writer.WriteInt(0);
                writer.WriteInt(1);
                writer.WriteLong(shards.Uid);
                writer.WriteInt(4);
            }));
        }
        Upgrade();
        test.TakeSent();

        Upgrade();

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Hex(LapenshardPacket.Upgrade(0, ShardId, (LapenshardSlot) 0, success: false)) }));
        Assert.That(session.Currency.Meso, Is.EqualTo(4000));
        Assert.That(session.Item.Inventory.Get(crystals.Uid)!.Amount, Is.EqualTo(30));
        Assert.That(session.Item.Inventory.Find(NextShardId).Sum(item => item.Amount), Is.EqualTo(1));
    }
}
