using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A random hair pick (Beauty 7) is sent only from a random shop's dialog (type 2, uibeautyshopdialog.cpp:1841). In a
// style shop it took the shop's style fee (0 in the KR hair shop 504) and picked one of its rows.
public class BeautyRandomHairTests {
    private const int ShopId = 504;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    // pickable: the shop's row has a hair item with a default hair, the hair palette exists and the character wears a
    // hair, so the pick can be made.
    private void Start(BeautyShopType type, bool pickable = false, ShopCurrencyType currency = ShopCurrencyType.Meso) {
        test = new TestGameSession();
        if (pickable) {
            test.Register(TestGameSession.Metadata(10200001, EquipSlot.HR) with { DefaultHairs = [new DefaultHairMetadata(MinScale: 0.5f, MaxScale: 1f)] });
            test.Store(TestGameSession.Metadata(10200002, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
            test.SetTable(new ColorPaletteTable(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
                [Constant.HairPaletteId] = new Dictionary<int, ColorPaletteTable.Entry> {
                    [0] = new(default, default, default, 0, 0),
                },
            }));
            test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
            test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
            test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
            test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        }
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        var style = new BeautyShopCostMetadata(currency, 300, string.Empty, 0);
        var color = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 0, string.Empty, 0);
        var row = new BeautyShopItem(10200001, style, 1, 0, 0, 0, ShopItemLabel.None);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(ShopId, BeautyShopCategory.Hair, 0, style, color, false, false, 0, 0,
            ItemTag.None, [row], []), [row]) {
            Type = type,
        };
        session.Currency.Meso = 5000;
        session.Currency.Meret = 5000;
        test.TakeSent();
    }

    // Beauty 7: the shop id, no voucher, then the long the shop answer carried.
    private void Pick() {
        new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(7);
            writer.WriteInt(ShopId);
            writer.WriteBool(false);
            writer.WriteLong(0);
        }));
    }

    [TestCase(BeautyShopType.Default)]
    [TestCase(BeautyShopType.Modify)]
    [TestCase(BeautyShopType.Save)]
    public void APickOutsideARandomShopIsRefused(BeautyShopType type) {
        Start(type);

        Pick();

        Assert.That(session.Currency.Meso, Is.EqualTo(5000L));
    }

    [Test]
    public void APickInARandomShopTakesTheStyleFee() {
        Start(BeautyShopType.Random, pickable: true);

        Pick();

        Assert.That(session.Currency.Meso, Is.EqualTo(4700L));
        Assert.That(session.Item.Equips.Get(EquipSlot.HR)?.Id, Is.EqualTo(10200001));
    }

    // The fee is taken only once the pick can be made: with no metadata for the row's hair (not pickable) it took
    // the merets and gave nothing.
    [Test]
    public void APickThatFindsNoHairKeepsTheMerets() {
        Start(BeautyShopType.Random, currency: ShopCurrencyType.Meret);

        Pick();

        Assert.That(session.Currency.Meret, Is.EqualTo(5000L));
    }

    [Test]
    public void APickWithNoWornHairKeepsTheMerets() {
        Start(BeautyShopType.Random, pickable: true, currency: ShopCurrencyType.Meret);
        Assert.That(session.Item.Equips.Unequip(session.Item.Equips.Get(EquipSlot.HR)!.Uid), Is.True);

        Pick();

        Assert.That(session.Currency.Meret, Is.EqualTo(5000L));
    }

    // Beauty 12 "keep the old hair" with no random pick waiting gives nothing; it gave the shop's return coupon each
    // time it was sent.
    [Test]
    public void AKeepAnswerWithNoPickGivesNoCoupon() {
        const int coupon = 20300200;
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(coupon));
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 300, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(508, BeautyShopCategory.Hair, 0, fee, fee, true, false, coupon, 0,
            ItemTag.None, [], []), []) {
            Type = BeautyShopType.Random,
        };
        Assert.That(session.Field!.ItemDrop.CreateItem(coupon), Is.Not.Null);

        for (int i = 0; i < 3; i++) {
            new BeautyHandler {
                ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
                ServerTableMetadata = test.ServerTableMetadata,
            }.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(12);
                writer.WriteBool(false);
            }));
        }

        Assert.That(session.Item.Inventory.Filter(item => item.Id == coupon), Is.Empty);
    }

    // A pick waiting for its answer ends when another shop opens (Beauty 23, a coupon of shop 600 whose return coupon
    // is 20300300): the answer took the return coupon of the shop open at the time, not of the shop of the pick.
    [Test]
    public void AShopOpenedAfterAPickEndsIt() {
        const int coupon = 20300300;
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(coupon));
        test.Register(TestGameSession.Metadata(10200001, EquipSlot.HR));
        Item worn = test.Store(TestGameSession.Metadata(10200002, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
        Item open = test.Store(TestGameSession.Metadata(20300100,
            function: new ItemMetadataFunction(ItemFunction.ItemChangeBeauty, "ItemChangeBeauty", "600", false)));
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 300, string.Empty, 0);
        var row = new BeautyShopItem(10200001, fee, 1, 0, 0, 0, ShopItemLabel.None);
        test.SetServerTable(new BeautyShopTable(new Dictionary<int, BeautyShopMetadata> {
            [600] = new(600, BeautyShopCategory.Hair, 0, fee, fee, true, false, coupon, 0, ItemTag.None, [row], []),
        }));
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        session.Beauty.SavePreviousHair(worn);
        var handler = new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        };

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(23);
            writer.WriteLong(open.Uid);
        }));
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteBool(false);
        }));

        Assert.That(session.BeautyShop?.Metadata.Id, Is.EqualTo(600));
        Assert.That(session.Item.Inventory.Filter(item => item.Id == coupon), Is.Empty);

        // The shop's own pick still gets its return coupon on "keep the old hair".
        session.Beauty.SavePreviousHair(worn);
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteBool(false);
        }));
        Assert.That(session.Item.Inventory.Filter(item => item.Id == coupon), Has.Count.EqualTo(1));
    }

    // Beauty 12's byte is the slot the player keeps (UIBeautyShopDialog::SendBeautyMode12): 0 the hair worn before the
    // pick, 1 the new hair. It was read as a bool, so any other value kept the new hair and ended the pick.
    [Test]
    public void ASlotOtherThanTheTwoStylesIsDropped() {
        const int coupon = 20300200;
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(coupon));
        Item worn = test.Store(TestGameSession.Metadata(10200002, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        session.Beauty.SavePreviousHair(worn);
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 300, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(508, BeautyShopCategory.Hair, 0, fee, fee, true, false, coupon, 0,
            ItemTag.None, [], []), []) {
            Type = BeautyShopType.Random,
        };
        test.TakeSent();
        var handler = new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        };

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteByte(2);
        }));
        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(session.Beauty.HasPreviousHair, Is.True);

        // Slot 0 still takes the hair worn before and gives the return coupon.
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(12);
            writer.WriteByte(0);
        }));
        Assert.That(session.Beauty.HasPreviousHair, Is.False);
        Assert.That(session.Item.Inventory.Filter(item => item.Id == coupon), Has.Count.EqualTo(1));
    }
    // "Keep the old hair" with a random pick waiting, in a shop with a return coupon.
    private void StartReturn(int coupon) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(coupon));
        Item worn = test.Store(TestGameSession.Metadata(10200002, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        session.Beauty.SavePreviousHair(worn);
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 300, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(508, BeautyShopCategory.Hair, 0, fee, fee, true, false, coupon, 0,
            ItemTag.None, [], []), []) {
            Type = BeautyShopType.Random,
        };
        test.TakeSent();
    }

    private void KeepOldHair() => new BeautyHandler {
        ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
        ServerTableMetadata = test.ServerTableMetadata,
    }.Handle(session, TestGameSession.Packet(writer => {
        writer.WriteByte(12);
        writer.WriteByte(0);
    }));

    private long[] Rows(int itemId) {
        using var context = new Ms2Context(test.Options);
        return context.Item.AsNoTracking().Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).Select(row => row.Id).ToArray();
    }

    // The coupon and the hair put back are stored in one transaction, before the coupon is in the bag.
    [Test]
    public void TheReturnCoupon_IsStoredWithTheHairPutBack() {
        const int coupon = 20300200;
        StartReturn(coupon);
        long? hairRow = null;
        test.OnSend = packet => {
            if (TestGameSession.Op(packet) == SendOp.ItemInventory && hairRow == null) {
                using var context = new Ms2Context(test.Options);
                long worn = session.Item.Equips.Get(EquipSlot.HR)!.Uid;
                hairRow = context.Item.AsNoTracking().Single(row => row.Id == worn).Slot;
            }
        };

        KeepOldHair();
        test.OnSend = null;

        Assert.Multiple(() => {
            Assert.That(hairRow, Is.EqualTo((long) EquipSlot.HR), "the hair is stored worn when the coupon arrives");
            Assert.That(session.Item.Inventory.Find(coupon).Select(item => item.Uid), Is.EqualTo(Rows(coupon)));
            Assert.That(Rows(coupon), Has.Length.EqualTo(1));
        });
    }

    // The old hair's copy is not stored, so the player keeps the new hair: no coupon. Before, it came all the same.
    [Test]
    public void AHairNotPutBack_GivesNoCoupon() {
        const int coupon = 20300200;
        StartReturn(coupon);
        test.FailSave = TestGameSession.NewItem(10200002);

        KeepOldHair();
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(coupon), Is.Empty);
            Assert.That(Rows(coupon), Is.Empty);
            Assert.That(test.TakeSent().Select(System.Convert.ToHexString),
                Is.EqualTo(new[] { System.Convert.ToHexString(BeautyPacket.RandomHairResult(0, false).ToArray()) }));
        });
    }

    // The coupon's store is refused: it comes once, by mail, with the save that stores the hair.
    [Test]
    public void AReturnCouponWhoseStoreIsRefused_IsGivenOnce() {
        const int coupon = 20300200;
        StartReturn(coupon);
        bool refused = false;
        test.FailSave = context => !refused && (refused = TestGameSession.NewItem(coupon)(context));

        KeepOldHair();
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(refused, Is.True);
            Assert.That(session.Item.Inventory.Find(coupon), Is.Empty);
            Assert.That(test.Mailed(coupon), Is.Zero, "the hair is not stored yet");
        });
        session.Item.MailKept();
        Assert.That(test.Mailed(coupon), Is.Zero, "not in a store of its own before it");
        session.TrySavePurchase(session.Item.MailWithSave);
        session.TrySavePurchase(session.Item.MailWithSave);
        Assert.That((test.Mailed(coupon), session.Item.Inventory.Find(coupon).Count()), Is.EqualTo((1, 0)));
    }
}
