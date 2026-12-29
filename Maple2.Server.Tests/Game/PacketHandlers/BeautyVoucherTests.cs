using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// "Use voucher" in a beauty shop: one item of the shop's own voucher tag pays and nothing else does; a voucher of another
// tag is never taken for it, and without the box no voucher is.
public class BeautyVoucherTests {
    private const int Worn = 10200901, New = 10200902, Hat = 11300905, Coat = 11400905, Ordinary = 20300035, Special = 20300244, Dyes = 20300038, ShopId = 508;
    private const long Merets = 1000;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    private void Start(ItemTag tag, BeautyShopCategory category, BeautyShopType type, params (int Id, ItemTag Tag, int Amount)[] vouchers) {
        test = new TestGameSession();
        test.SetTable(new ColorPaletteTable(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
            [Constant.HairPaletteId] = new Dictionary<int, ColorPaletteTable.Entry> { [7] = new(new Color(1, 2, 3, 255), default, default, 0, 0) },
        }));
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.Register(TestGameSession.Metadata(New, EquipSlot.HR) with { DefaultHairs = [new DefaultHairMetadata(MinScale: 0.5f, MaxScale: 1f)] });
        test.Store(TestGameSession.Metadata(Worn, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
        test.Store(TestGameSession.Metadata(Hat, EquipSlot.CP), 1, ItemGroup.Gear, EquipSlot.CP);
        test.Store(TestGameSession.Metadata(Coat, EquipSlot.CL), 1, ItemGroup.Gear, EquipSlot.CL);
        foreach ((int id, ItemTag voucher, int amount) in vouchers) {
            ItemMetadata metadata = TestGameSession.Metadata(id);
            test.Store(metadata with { Property = metadata.Property with { Tag = voucher } }, amount);
        }
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        session.Item.Equips.Get(EquipSlot.HR)!.Appearance = new HairAppearance(EquipColor.None, 1f, frontLength: 1f);
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meret, 170, string.Empty, 0);
        BeautyShopItem[] items = category == BeautyShopCategory.Dye ? [] : [new BeautyShopItem(New, fee, 1, 0, 0, 0, default)];
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(ShopId, category, fee, fee, false, false, 0, Ordinary, tag, items, []), items) { Type = type };
        session.Currency.Meret = Merets;
        test.TakeSent();
    }

    private void StartHair(params (int, ItemTag, int)[] vouchers) => Start(ItemTag.beauty_hair, BeautyShopCategory.Hair, BeautyShopType.Default, vouchers);

    private void Send(Action<ByteWriter> write) => new BeautyHandler {
        ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!, ServerTableMetadata = test.ServerTableMetadata,
    }.Handle(session, TestGameSession.Packet(write));

    // Beauty 3: the shop, the voucher flag, the item, the shop-open value, then its look.
    private void Buy(bool voucher) => Send(writer => {
        writer.WriteByte(3);
        writer.WriteByte();
        writer.WriteBool(voucher);
        writer.WriteInt(New);
        if (!ClientVersion.IsGms2) writer.WriteLong();
        writer.WriteClass<ItemAppearance>(new HairAppearance(EquipColor.None, 1f, frontLength: 1f));
    });

    // Beauty 7: the shop, the voucher flag, the shop-open value.
    private void Pick(bool voucher) => Send(writer => {
        writer.WriteByte(7);
        writer.WriteInt(ShopId);
        writer.WriteBool(voucher);
        if (!ClientVersion.IsGms2) writer.WriteLong();
    });

    private int Held(int id) => session.Item.Inventory.Filter(item => item.Id == id).Sum(item => item.Amount);

    private int HairId => session.Item.Equips.Get(EquipSlot.HR)!.Id;

    private byte[][] Beauty(byte command) => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Beauty && packet[2] == command).ToArray();

    [Test]
    public void OneVoucherPaysAndNoMerets() {
        StartHair((Ordinary, ItemTag.beauty_hair, 3));

        Buy(voucher: true);

        Assert.That((HairId, Held(Ordinary), session.Currency.Meret), Is.EqualTo((New, 2, Merets)));
        Assert.That(Beauty(9), Is.EqualTo(new[] { BeautyPacket.Voucher(Ordinary, 1).ToArray() }), "told once");
    }

    [Test]
    public void WithoutTheBoxTheMeretsPay() {
        StartHair((Ordinary, ItemTag.beauty_hair, 3));

        Buy(voucher: false);

        Assert.That((HairId, Held(Ordinary), session.Currency.Meret), Is.EqualTo((New, 3, Merets - 170)));
        Assert.That(Beauty(9), Is.Empty);
    }

    // The special voucher lies first in the bag.
    [Test]
    public void OfBothVouchersTheShopsOwnIsTaken() {
        StartHair((Special, ItemTag.beauty_hair_special, 2), (Ordinary, ItemTag.beauty_hair, 1));

        Buy(voucher: true);
        Assert.That((Held(Special), Held(Ordinary), session.Currency.Meret), Is.EqualTo((2, 0, Merets)));

        Buy(voucher: true); // the last one is gone: neither the special one nor merets step in
        Assert.That((Held(Special), Held(Ordinary), session.Currency.Meret), Is.EqualTo((2, 0, Merets)));
        Assert.That(Beauty(8), Is.EqualTo(new[] { BeautyPacket.Error(BeautyError.none).ToArray() }), "one answer to the refused one");
    }

    [Test]
    public void ASpecialVoucherIsNotTakenForAnOrdinaryOne() {
        StartHair((Special, ItemTag.beauty_hair_special, 1));

        Buy(voucher: true);

        Assert.That((HairId, Held(Special), session.Currency.Meret), Is.EqualTo((Worn, 1, Merets)));
        Assert.That(Beauty(8), Is.EqualTo(new[] { BeautyPacket.Error(BeautyError.none).ToArray() }));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TheRandomShopTakesItsSpecialVoucherOnly(bool special) {
        Start(ItemTag.beauty_hair_special, BeautyShopCategory.Hair, BeautyShopType.Random,
            special ? [(Ordinary, ItemTag.beauty_hair, 1), (Special, ItemTag.beauty_hair_special, 1)] : [(Ordinary, ItemTag.beauty_hair, 1)]);

        Pick(voucher: true);

        Assert.That((HairId, Held(Ordinary), Held(Special), session.Currency.Meret), Is.EqualTo((special ? New : Worn, 1, 0, Merets)));
        // code none: refused for the voucher, whose text is the notice beside it
        Assert.That(Beauty(8), Is.EqualTo(special ? [] : new[] { BeautyPacket.Error(BeautyError.none).ToArray() }));
    }

    // A store that fails takes neither the voucher nor merets.
    [Test]
    public void AVoucherOfAHairNotStoredStays() {
        StartHair((Ordinary, ItemTag.beauty_hair, 1));
        test.FailSave = _ => true;

        Buy(voucher: true);

        test.FailSave = null;
        Assert.That((HairId, Held(Ordinary), session.Currency.Meret), Is.EqualTo((Worn, 1, Merets)));
    }

    // The dye window sets the flag for as many entries as the bag has vouchers (IItemCustomizeEventListener::UseFreeTry,
    // one try for each entry) and lets merets pay for the rest. The second flagged entry finds the voucher gone.
    [TestCase(false, 170)]
    [TestCase(true, 0)]
    public void EachDyeIsPaidOnItsOwn(bool secondFlagged, int merets) {
        Start(ItemTag.beauty_itemcolor, BeautyShopCategory.Dye, BeautyShopType.Modify, (Dyes, ItemTag.beauty_itemcolor, 1), (Ordinary, ItemTag.beauty_hair, 1));
        Item hat = session.Item.Equips.Get(EquipSlot.CP)!, coat = session.Item.Equips.Get(EquipSlot.CL)!;
        var color = new EquipColor(new Color(9, 9, 9, 255));

        Send(writer => {
            writer.WriteByte(22);
            writer.WriteByte(2);
            foreach ((Item item, bool voucher, ItemAppearance look) in new (Item, bool, ItemAppearance)[] {
                         (coat, true, new ItemAppearance(color)), (hat, secondFlagged, new CapAppearance(color)) }) {
                writer.WriteBool(true);
                writer.WriteByte();
                writer.WriteBool(voucher);
                writer.WriteByte();
                writer.WriteInt();
                writer.WriteLong();
                writer.WriteLong(item.Uid);
                writer.WriteInt(item.Id);
                writer.WriteClass<ItemAppearance>(look);
            }
        });

        Assert.That((Held(Dyes), Held(Ordinary), session.Currency.Meret), Is.EqualTo((0, 1, Merets - merets)));
        Assert.That(Beauty(8), Has.Length.EqualTo(secondFlagged ? 1 : 0), "the entry without a voucher is refused");
    }
}
