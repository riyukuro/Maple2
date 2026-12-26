using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Tests.Game;
using Ms2.Net;
using Ms2.Net.Packets;
using Ms2.Net.Wire;
using ItemMergePacket = Maple2.Server.Game.Packets.ItemMergePacket;
using LimitBreakPacket = Maple2.Server.Game.Packets.LimitBreakPacket;
using ChangeAttributesPacket = Maple2.Server.Game.Packets.ChangeAttributesPacket;
using ChangeAttributesScrollPacket = Maple2.Server.Game.Packets.ChangeAttributesScrollPacket;
using ItemDismantlePacket = Maple2.Server.Game.Packets.ItemDismantlePacket;
using ItemExtractionPacket = Maple2.Server.Game.Packets.ItemExtractionPacket;
using ItemRepackPacket = Maple2.Server.Game.Packets.ItemRepackPacket;
using ItemSocket = Maple2.Model.Game.ItemSocket;
using ItemTransfer = Maple2.Model.Game.ItemTransfer;
using ModelSlot = Maple2.Model.Enum.EquipSlot;

namespace Maple2.Server.Tests.Global;

// The item windows' packets: storage, enchant, attributes, merge, sockets, scrolls, pets, locks and the rest.
public partial class ClientReaderTests {
    // The item as the client's bag holds it before the packet.
    private static EquipItem Held(long uid = 8001) => uid switch {
        8001 => new EquipItem { Id = GearId, Uid = 8001, Rarity = 4, InventorySlot = 12 },
        8003 => new EquipItem { Id = PetId, Uid = 8003, Rarity = 3 },
        _ => null!,
    };

    private static Item PetItem() => new(TestGameSession.Metadata(PetId), 3) { Uid = 8003, Slot = 2, Pet = new ItemPet { Name = "pet", Exp = 1234, Level = 6 } };

    private static ByteReader Request(IOutPacket packet, RecvOp op) {
        var writer = new ByteWriter();
        writer.Write<ushort>(Client.Number(packet.Op));
        packet.Write(writer);
        byte[] bytes = writer.ToArray();
        WireNumbers.ReadGms2(bytes, bytes.Length);
        Assert.That((RecvOp) BitConverter.ToUInt16(bytes), Is.EqualTo(op));
        return new ByteReader(bytes, sizeof(ushort));
    }

    // The item body that ends a packet, read into the item the client holds.
    private static void EndsWithGear(ByteReader reader) {
        IsGear(ItemReader.ReadBodyCopy(reader, Held(), Client));
        AtEnd(reader);
    }

    private static T To<T>(object? message) {
        Assert.That(message, Is.InstanceOf<T>());
        return (T) message!;
    }

    [Test]
    public void Storage() {
        T Read<T>(ByteWriter packet) {
            ByteReader reader = Wire(packet, Inbound.StorageInventory);
            var message = To<T>(StorageMessage.Read(reader, 0, Client));
            AtEnd(reader);
            return message;
        }

        IsGear(Read<StorageMessage.Add>(StorageInventoryPacket.Add(Gear())).Item);
        IsGear(Read<StorageMessage.ItemBatch>(StorageInventoryPacket.Load([Gear(), Gear()])).Records[1]);
        IsGear(Read<StorageMessage.ListLoad>(StorageInventoryPacket.Reload([Gear(), Gear()])).Records[1]);
        Assert.Multiple(() => {
            Assert.That(Read<StorageMessage.Remove>(StorageInventoryPacket.Remove(8001)).Uid, Is.EqualTo(8001));
            Assert.That(Read<StorageMessage.CountSet>(StorageInventoryPacket.Update(8001, 3)), Is.EqualTo(new StorageMessage.CountSet(0, 8001, 3)));
            Assert.That(Read<StorageMessage.Swap>(StorageInventoryPacket.Move(8001, 4, 8002, 5)), Is.EqualTo(new StorageMessage.Swap(0, 8001, 4, 8002, 5)));
            Assert.That(Read<StorageMessage.Currency>(StorageInventoryPacket.UpdateMesos(5_000_000_000)).Meso, Is.EqualTo(5_000_000_000));
            Assert.That(Read<StorageMessage.Begin>(StorageInventoryPacket.SlotsUsed(7)).Total, Is.EqualTo(7));
            Assert.That(Read<StorageMessage.Extend>(StorageInventoryPacket.SlotsExpanded(36)).Extended, Is.EqualTo(36));
            Assert.That(Read<StorageMessage.Error>(StorageInventoryPacket.Error((StorageInventoryError) 5)).Code, Is.EqualTo(5));
        });
        Read<StorageMessage.Clear>(StorageInventoryPacket.Reset());
        Read<StorageMessage.Close>(StorageInventoryPacket.ExpandEffect());
        Read<StorageMessage.Reset>(StorageInventoryPacket.OpenDialog());
    }

    [Test]
    public void FurnishingStorageItem() {
        ByteReader reader = Wire(FurnishingStoragePacket.Add(Gear()), Inbound.FurnishingStorage);
        FurnishingStorage read = FurnishingStorage.Read(reader, Client);
        AtEnd(reader);
        Assert.That((read.ItemId, read.Uid, read.Rarity, read.Slot, read.Item.Amount, read.Item.Enchant.Level), Is.EqualTo((GearId, 8001L, (byte) 4, 12, 6, 7)));
        reader = Wire(FurnishingStoragePacket.Update(8001, 5), Inbound.FurnishingStorage);
        read = FurnishingStorage.Read(reader, Client);
        AtEnd(reader);
        Assert.That((read.Uid, read.Amount), Is.EqualTo((8001L, 5)));
    }

    [Test]
    public void ItemChanged() {
        var test = new TestGameSession();
        test.Start();
        ByteReader reader = Wire(ItemBindPacket.Bind(Gear()), Inbound.BindItem);
        BindItem bound = BindItem.Read(reader, Held, _ => null!, Client);
        AtEnd(reader);
        IsGear(bound.Item);

        EquipItem worn = Held();
        reader = Wire(ItemUpdatePacket.Update(test.Session.Player, Gear()), Inbound.ItemUpdate);
        ItemUpdate update = ItemUpdate.Read(reader, (_, uid) => (true, false, uid == worn.Uid ? worn : null!), Client);
        AtEnd(reader);
        Assert.That((update.ObjectId, update.Updated), Is.EqualTo((test.Session.Player.ObjectId, true)));
        IsGear(worn);
    }

    [Test]
    public void BadgeOnAndOff() {
        var test = new TestGameSession();
        test.Start();
        var badge = new Item(TestGameSession.Metadata(BadgeId)) { Uid = 8002, Badge = new ItemBadge(BadgeId, new bool[10]) };
        ByteReader reader = Wire(EquipPacket.EquipBadge(test.Session.Player, badge), Inbound.BadgeEquip);
        Assert.That(reader.ReadByte(), Is.Zero);
        (int objectId, EquipItem read) = ItemReader.ReadBadgeEquip(reader, Client);
        AtEnd(reader);
        Assert.That((objectId, read.Uid, read.GemId, read.BadgeSlot), Is.EqualTo((test.Session.Player.ObjectId, 8002L, BadgeId, (byte) badge.Badge.Type)));
        reader = Wire(EquipPacket.UnequipBadge(test.Session.Player, BadgeType.PetSkin), Inbound.BadgeEquip);
        Assert.That((reader.ReadByte(), reader.ReadInt(), reader.ReadByte()), Is.EqualTo(((byte) 1, test.Session.Player.ObjectId, (byte) BadgeType.PetSkin)));
        AtEnd(reader);
    }

    [Test]
    public void TradeItem() {
        ByteReader reader = Wire(TradePacket.AddItem(true, Gear()), Inbound.Trade);
        TradeMessage read = TradeMessage.Read(reader, Client);
        AtEnd(reader);
        Assert.That((read.Code, read.Flag, read.Id, read.TradeSlot), Is.EqualTo(((byte) 8, (byte) 1, 8001L, 12)));
        IsGear(read.Item);
        reader = Request(new TradeRequest(8, 8001, 6, 12), RecvOp.Trade);
        Assert.That(reader.ReadByte(), Is.EqualTo(8));
    }

    [Test]
    public void ScoreMade() {
        ByteReader reader = Wire(InstrumentPacket.ComposeScore(Gear()), Inbound.PlayInstrument);
        IsGear(To<InstrumentMessage.ScoreMade>(InstrumentMessage.Read(reader)).ReadItem(Held, Client));
    }

    [Test]
    public void Enchant() {
        ItemEnchantMessage Read(ByteWriter packet) {
            ByteReader reader = Wire(packet, Inbound.ItemEnchant);
            ItemEnchantMessage message = ItemEnchantMessage.Read(reader, Held, Client);
            AtEnd(reader);
            return message;
        }

        var rates = new Maple2.Model.Game.EnchantRates { Success = 30, Fodder = 8, Charge = 5 };
        var deltas = new Dictionary<BasicAttribute, BasicOption> { [BasicAttribute.MinWeaponAtk] = new(251), [BasicAttribute.Health] = new(30) };
        IngredientInfo[] ingredients = [new(ItemTag.CrystalPiece, 400), new(ItemTag.Onix, 12)];
        foreach (EnchantType type in new[] { EnchantType.Ophelia, EnchantType.Peachy }) {
            var info = To<ItemEnchantMessage.Info>(Read(ItemEnchantPacket.StageItem(type, Gear(), ingredients, deltas, rates, 2)));
            Assert.Multiple(() => {
                Assert.That((info.ExpMode, info.Uid), Is.EqualTo(((short) type, 8001L)));
                Assert.That(info.Ingredients, Is.EqualTo(new EnchantIngredient[] {
                    new(0, ItemTagMap.ToClient(ItemTag.CrystalPiece), 400), new(0, ItemTagMap.ToClient(ItemTag.Onix), 12),
                }));
                // A weapon's damage goes up by a rate, health by a number.
                Assert.That((info.OptionRates[(int) BasicAttribute.MinWeaponAtk], info.Options[(int) BasicAttribute.Health]), Is.EqualTo((0.251f, 30)));
                if (type == EnchantType.Ophelia) Assert.That(info.Rates, Is.EqualTo(new Ms2.Net.Packets.EnchantRates(30, 0, 0, 8, 5)));
            });
        }

        var success = To<ItemEnchantMessage.Success>(Read(ItemEnchantPacket.Success(Gear(), deltas)));
        IsGear(success.Item);
        Assert.That((success.OptionRates[(int) BasicAttribute.MinWeaponAtk], success.Options[(int) BasicAttribute.Health]), Is.EqualTo((0.251f, 30)));
        var failure = To<ItemEnchantMessage.Failure>(Read(ItemEnchantPacket.Failure(Gear(), 3)));
        IsGear(failure.Item);
        Assert.That(failure.FailType, Is.EqualTo(3));
        IsGear(To<ItemEnchantMessage.ItemUpdate>(Read(ItemEnchantPacket.Unknown15(Gear()))).Item);
        Assert.That(To<ItemEnchantMessage.ChargeChanged>(Read(ItemEnchantPacket.UpdateExp(8001, 2500))).Charge, Is.EqualTo(2500));
        var charges = To<ItemEnchantMessage.FailStackInfo>(Read(ItemEnchantPacket.UpdateCharges([8004, 8005], 9, 2, rates)));
        Assert.That((charges.FailStack, charges.FailStackCount, charges.Uids.Count, charges.Rates.RateFifth), Is.EqualTo((9, 2, 2, 5f)));
        Assert.That(To<ItemEnchantMessage.FailStackList>(Read(ItemEnchantPacket.UpdateFodder([8004], 2))).Uids, Is.EqualTo(new[] { 8004L }));
        To<ItemEnchantMessage.Refunded>(Read(ItemEnchantPacket.Refund()));
        Assert.That(To<ItemEnchantMessage.Error>(Read(ItemEnchantPacket.Error((ItemEnchantError) 4))).Code, Is.EqualTo(4));
    }

    [Test]
    public void EnchantScroll() {
        var context = new EnchantScrollReadContext { ScrollUid = 8001, TargetLevel = 10, Find = Held };
        T Read<T>(ByteWriter packet) {
            ByteReader reader = Wire(packet, Inbound.EnchantScroll);
            var message = To<T>(EnchantScrollMessage.Read(reader, context, Client));
            AtEnd(reader);
            return message;
        }

        var open = Read<EnchantScrollMessage.Open>(EnchantScrollPacket.UseScroll(Gear(),
            new EnchantScrollMetadata(EnchantScrollType.Random, 50, 60, [8, 9, 10], [1, 2, 3], [4, 5])));
        Assert.That((open.TargetLevel, open.LevelMin, open.LevelMax, open.EquipTypes.Count, open.Ranks.Count, open.RandomMin, open.RandomMax),
            Is.EqualTo((10, (ushort) 50, (ushort) 60, 3, 2, 8, 10)));

        var low = new Dictionary<BasicAttribute, BasicOption> { [BasicAttribute.MinWeaponAtk] = new(100) };
        var high = new Dictionary<BasicAttribute, BasicOption> { [BasicAttribute.MinWeaponAtk] = new(251), [BasicAttribute.Health] = new(30) };
        var preview = Read<EnchantScrollMessage.Preview>(EnchantScrollPacket.Preview(Gear(), EnchantScrollType.Random, low, high));
        Assert.That((preview.RowsRead, preview.Rows.Count, preview.High.Count), Is.EqualTo((true, 1, 2)));
        IsGear(Read<EnchantScrollMessage.Result>(EnchantScrollPacket.Enchant(Gear())).Item);
        Assert.That(Read<EnchantScrollMessage.Result>(EnchantScrollPacket.Error((EnchantScrollError) 3)).Code, Is.EqualTo(3));
        Assert.That(Read<EnchantScrollMessage.Reward>(EnchantScrollPacket.Reward([(GearId, 4)])).Items, Is.EqualTo(new[] { (GearId, 4) }));
    }

    [Test]
    public void LimitBreak() {
        ByteReader reader = Wire(LimitBreakPacket.StageItem(Gear(), Gear(), [new IngredientInfo(ItemTag.CrystalPiece, 90)], 1_500_000), Inbound.LimitBreak);
        var read = Ms2.Net.Packets.LimitBreakPacket.Read(reader, Client);
        Assert.That((read.Uid, read.Fee, read.Ingredients.Single().Count), Is.EqualTo((8001L, (long?) 1_500_000, 90)));
        EndsWithGear(reader);
        reader = Wire(LimitBreakPacket.LimitBreak(Gear()), Inbound.LimitBreak);
        Assert.That(Ms2.Net.Packets.LimitBreakPacket.Read(reader, Client).Uid, Is.EqualTo(8001));
        EndsWithGear(reader);
    }

    [Test]
    public void Merge() {
        Ms2.Net.Packets.ItemMergePacket Read(ByteWriter packet, out ByteReader reader) {
            reader = Wire(packet, Inbound.ItemMerge);
            return Ms2.Net.Packets.ItemMergePacket.Read(reader, Client);
        }

        Assert.That(Read(ItemMergePacket.Stage([8004, 8005]), out ByteReader reader).Materials, Is.EqualTo(new[] { 8004L, 8005L }));
        AtEnd(reader);
        var entry = new ItemMergeTable.Entry(1, 1000, [new ItemComponent(30000001, 1, 5, ItemTag.None)],
            new Dictionary<BasicAttribute, ItemMergeTable.Option> { [BasicAttribute.Strength] = new([new(1, 9)], [new(0, 0)], [1]) },
            new Dictionary<SpecialAttribute, ItemMergeTable.Option> { [SpecialAttribute.BossNpcDamage] = new([new(0, 0)], [new(10, 40)], [1]) });
        MergeOptionProxy proxy = Read(ItemMergePacket.Select(entry, 2), out reader).Proxy;
        AtEnd(reader);
        Assert.That((proxy.Meso, proxy.Step, proxy.Ingredients.Single()), Is.EqualTo((2000L, 1, new MergeIngredient(30000001, 0, 10))));
        var result = Read(ItemMergePacket.Empower(Gear()), out reader);
        Assert.That((result.IsResult, result.Uid), Is.EqualTo((true, 8001L)));
        EndsWithGear(reader);
        var revert = Read(ItemMergePacket.Remove(Gear()), out reader);
        Assert.That((revert.IsRevert, revert.Uid), Is.EqualTo((true, 8001L)));
        EndsWithGear(reader);
        Assert.That(Read(ItemMergePacket.Error((ItemMergeError) 8), out reader).Error, Is.EqualTo(8));
        AtEnd(reader);
    }

    [Test]
    public void Sockets() {
        ItemSocketSystemPacket Read(ByteWriter packet) => ItemSocketSystemPacket.Read(Wire(packet, Inbound.ItemSocketSystem), Client);

        Item gear = Gear();
        gear.Transfer = new ItemTransfer(TransferFlag.None);
        var unlock = Read(ItemSocketPacket.UnlockSocket(true, gear));
        var gem = new ItemGemstone(40000001, new Maple2.Model.Game.ItemBinding(44, "owner"), new Maple2.Model.Game.ItemStats());
        var worn = Read(ItemSocketPacket.EquipGemstone(8001, 1, gem));
        var upgraded = Read(ItemSocketPacket.UpgradeGemstone(8001, 1, true, 8006, gem));
        var off = Read(ItemSocketPacket.UnequipGemstone(8001, 1, 8006));
        var rate = Read(ItemSocketPacket.StageUnlockSocket(gear, 0.4f));
        var error = Read(ItemSocketPacket.Error(4, (ItemSocketError) 6));
        Assert.Multiple(() => {
            Assert.That((unlock.Valid, unlock.Uid, unlock.Socket.MaxSlot, unlock.Transfer != null), Is.EqualTo((true, 8001L, (byte) 3, true)));
            Assert.That((worn.Uid, worn.Slot, worn.Gem!.BindName), Is.EqualTo((8001L, (byte) 1, "owner")));
            Assert.That((upgraded.Success, upgraded.ItemUid, upgraded.Gem != null), Is.EqualTo((true, 8006L, true)));
            Assert.That((off.Uid, off.Slot), Is.EqualTo((8001L, (byte) 1)));
            Assert.That((rate.ItemUid, rate.Rate), Is.EqualTo((8001L, 0.4f)));
            Assert.That((error.ErrorOp, error.Result), Is.EqualTo(((byte) 4, 6)));
        });
    }

    [Test]
    public void Attributes() {
        foreach (ByteWriter packet in new[] { ChangeAttributesPacket.PreviewItem(Gear()), ChangeAttributesPacket.SelectItem(Gear()) }) {
            ByteReader reader = Wire(packet, Inbound.ChangeAttributes);
            Assert.That(Ms2.Net.Packets.ChangeAttributesPacket.Read(reader, Client).ApplyUid, Is.EqualTo(8001));
            EndsWithGear(reader);
        }
        foreach (ByteWriter packet in new[] { ChangeAttributesScrollPacket.PreviewItem(Gear()), ChangeAttributesScrollPacket.SelectItem(Gear()) }) {
            ByteReader reader = Wire(packet, Inbound.ChangeAttributesScroll);
            Assert.That(Ms2.Net.Packets.ChangeAttributesScrollPacket.Read(reader).Uid, Is.EqualTo(8001));
            EndsWithGear(reader);
        }
        ByteReader error = Wire(ChangeAttributesPacket.Error((ChangeAttributesError) 3), Inbound.ChangeAttributes);
        Assert.That(Ms2.Net.Packets.ChangeAttributesPacket.Read(error, Client).Code, Is.EqualTo(3));
        AtEnd(error);
    }

    [Test]
    public void Repack() {
        ByteReader reader = Wire(ItemRepackPacket.Commit(Gear()), Inbound.ItemRepackage);
        Ms2.Net.Packets.ItemRepackPacket.Read(reader);
        Assert.That(Ms2.Net.Packets.ItemRepackPacket.ReadRepackedHead(reader), Is.EqualTo(((short) 0, 8001L)));
        EndsWithGear(reader);
    }

    [Test]
    public void ItemLock() {
        ByteReader reader = Wire(ItemLockPacket.Commit([Gear(), Gear()]), Inbound.ItemLock);
        var applied = To<ItemLockMessage.Applied>(ItemLockMessage.Read(reader, Held, Client));
        AtEnd(reader);
        IsGear(applied.Items[1].Item);
        reader = Request(new ItemLockSelectRequest(1, 8001), RecvOp.RequestItemLock);
        Assert.That((reader.ReadByte(), reader.ReadByte(), reader.ReadLong()), Is.EqualTo(((byte) 1, (byte) 1, 8001L)));
        AtEnd(reader);
    }

    [Test]
    public void Pets() {
        T Read<T>(ByteWriter packet, Inbound op, Func<ByteReader, object> read) {
            ByteReader reader = Wire(packet, op);
            var message = To<T>(read(reader));
            AtEnd(reader);
            return message;
        }
        PetResponse Response(ByteWriter packet) => Read<PetResponse>(packet, Inbound.ResponsePet, reader => PetResponse.Read(reader, Client, Held));
        T Bag<T>(ByteWriter packet) => Read<T>(packet, Inbound.PetInventory, reader => PetInventoryMessage.Read(reader, Client));

        Item pet = PetItem();
        PetResponse info = Response(PetPacket.PetInfo(77, pet));
        PetResponse update = Response(PetPacket.ItemUpdate(77, pet));
        PetResponse evolved = Response(PetPacket.Evolve(77, pet));
        PetResponse level = Response(PetPacket.LevelUp(77, pet));
        PetResponse exp = Response(PetPacket.Fusion(77, pet));
        PetResponse name = Response(PetPacket.Rename(77, pet.Pet!));
        Assert.Multiple(() => {
            Assert.That((info.OwnerId, info.Item.Uid, info.Item.Item.PetName), Is.EqualTo((77, 8003L, "pet")));
            Assert.That((update.OwnerId, update.Item.Uid, update.Item.Item.PetName), Is.EqualTo((77, 8003L, "pet")));
            Assert.That((evolved.OwnerId, evolved.Uid), Is.EqualTo((77, 8003L)));
            Assert.That((level.Uid, level.Value), Is.EqualTo((8003L, 6)));
            Assert.That((exp.Uid, exp.Exp), Is.EqualTo((8003L, 1234L)));
            Assert.That((name.Identity.Name, name.Identity.Level), Is.EqualTo(("pet", (short) 6)));
        });

        IsGear(Bag<PetInventoryMessage.Add>(PetInventoryPacket.Add(Gear())).Item);
        IsGear(Bag<PetInventoryMessage.Load>(PetInventoryPacket.Load([Gear(), Gear()])).Items[1]);
        Assert.That(Bag<PetInventoryMessage.Update>(PetInventoryPacket.Update(8001, 3)), Is.EqualTo(new PetInventoryMessage.Update(8001, 3)));
        Assert.That(Bag<PetInventoryMessage.Move>(PetInventoryPacket.Move(8001, 1, 8002, 2)), Is.EqualTo(new PetInventoryMessage.Move(8001, 1, 8002, 2)));
    }

    [Test]
    public void SmallItemWindows() {
        T Read<T>(ByteWriter packet, Inbound op, Func<ByteReader, object> read) {
            ByteReader reader = Wire(packet, op);
            var message = To<T>(read(reader));
            AtEnd(reader);
            return message;
        }

        var extracted = Read<Ms2.Net.Packets.ItemExtractionPacket>(ItemExtractionPacket.Extract(8001, 2, Gear()), Inbound.GlamourAnvil, Ms2.Net.Packets.ItemExtractionPacket.Read);
        Assert.That((extracted.ItemUid, extracted.ResultUid, extracted.Count), Is.EqualTo((8001L, 8001L, (ushort) 2)));
        var staged = Read<Ms2.Net.Packets.ItemDismantlePacket>(ItemDismantlePacket.Stage(8001, 4, 6), Inbound.ItemDismantle, Ms2.Net.Packets.ItemDismantlePacket.Read);
        Assert.That(staged.Slots.Single(), Is.EqualTo(new DismantleSlot(4, 8001, 6)));
        var reward = Read<Ms2.Net.Packets.ItemDismantlePacket>(ItemDismantlePacket.Result(1, new Dictionary<int, int> { [GearId] = 3 }), Inbound.ItemDismantle, Ms2.Net.Packets.ItemDismantlePacket.Read);
        Assert.That(reward.Rewards.Single(), Is.EqualTo(new DismantleReward(GearId, 3)));
        var preview = Read<Ms2.Net.Packets.ItemDismantlePacket>(ItemDismantlePacket.Preview(new Dictionary<int, (int, int)> { [GearId] = (1, 3) }), Inbound.ItemDismantle, Ms2.Net.Packets.ItemDismantlePacket.Read);
        Assert.That(preview.Previews.Single(), Is.EqualTo(new DismantlePreview(GearId, 1, 3)));
        var box = Read<ItemBoxResult>(ItemBoxPacket.Open(GearId, 2), Inbound.ItemBox, ItemBoxResult.Read);
        Assert.That(box.Opened, Is.EqualTo(2));
        var shard = Read<LapenshardMessage.UpgradeResult>(LapenshardPacket.Upgrade(8001, GearId, (LapenshardSlot) 1), Inbound.Lapenshard, LapenshardMessage.Read);
        Assert.That((shard.Uid, shard.ItemId, shard.Success), Is.EqualTo((8001L, GearId, true)));
    }

    // The doll's items carry their slot by name (global client 140c1e760).
    [Test]
    public void FittingDoll() {
        FittingDollMessage Read(ByteWriter packet) {
            ByteReader reader = Wire(packet, Inbound.FittingDoll);
            FittingDollMessage message = FittingDollMessage.Read(reader, Client, true);
            AtEnd(reader);
            return message;
        }
        void IsOnDoll(FittingDollMessage.DollItem read) {
            Assert.That((read.Uid, read.Slot), Is.EqualTo((8001L, (byte) Ms2.Net.Packets.EquipSlot.CL)));
            read.Item.InventorySlot = 12; // a doll's item has no place in a bag
            IsGear(read.Item);
        }

        const long dollUid = 0x0102030405060708;
        var cube = new PlotCube(TestGameSession.Metadata(50200001), dollUid) {
            Position = new Vector3B(1, 2, 3), Rotation = 90, Type = PlotCube.CubeType.Default,
        };
        var doll = new FieldFittingDoll(9000, cube, null!, new FunctionCubeMetadata.FittingDollData(Gender.Male, 0));
        Item worn = Gear();
        worn.Slot = (short) ModelSlot.CL;

        var spawn = To<FittingDollMessage.Spawn>(Read(FittingDollPacket.Load(doll, [worn, worn])));
        Assert.That((spawn.Kind, spawn.InstanceId, spawn.Field28, spawn.HasItems), Is.EqualTo((9000, dollUid, 50200001, true)));
        Assert.That((spawn.Position, spawn.Rotation), Is.EqualTo((doll.Position, doll.Rotation)));
        Assert.That(spawn.Items, Has.Count.EqualTo(2));
        IsOnDoll(spawn.Items[1]);
        Assert.That(To<FittingDollMessage.Spawn>(Read(FittingDollPacket.Load(doll, []))).HasItems, Is.False);
        Assert.That(Read(FittingDollPacket.Remove(doll)), Is.EqualTo(new FittingDollMessage.Remove(9000)));
        var putOn = To<FittingDollMessage.Equip>(Read(FittingDollPacket.PutOn(doll, worn)));
        Assert.That(putOn.DollUid, Is.EqualTo(dollUid));
        IsOnDoll(putOn.Item);
        Assert.That(Read(FittingDollPacket.PutOff(doll, ModelSlot.CL)), Is.EqualTo(new FittingDollMessage.Unequip(dollUid, (byte) Ms2.Net.Packets.EquipSlot.CL)));
        Assert.That(Read(FittingDollPacket.Transform(doll, (FittingDollRules.TransformResult) 0x17)), Is.EqualTo(new FittingDollMessage.Pose(dollUid, 0x17)));
        Assert.That(Read(FittingDollPacket.Error((FittingDollRules.Error) 5)), Is.EqualTo(new FittingDollMessage.Notice(5)));
    }
}
