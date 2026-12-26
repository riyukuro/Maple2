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

// The shop's window switches its input off with each request and on again with the changed item or a beauty error
// (uibeautyshopdialog.cpp:1823, FUN_1418ca380), and the dye window counts one answer for each entry: every refusal is
// answered with one error. None is the one that shows no text, for a request a notice or a box has answered already.
public class BeautyRefusalAnswerTests {
    private const int Hair = 10200901, Other = 10200902, Hat = 11300905, Coupon = 20300001;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item worn = null!;
    private Item hat = null!;

    private void Start(BeautyShopCategory category = BeautyShopCategory.Hair, BeautyShopType type = BeautyShopType.Default, ItemMetadata? row = null,
                       ShopCurrencyType currency = ShopCurrencyType.Meso, short level = 0, ItemTag coupon = ItemTag.None, bool palette = true, bool rows = true) {
        test = new TestGameSession();
        test.SetTable(new ColorPaletteTable(!palette ? new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>>()
            : new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
                [Constant.HairPaletteId] = new Dictionary<int, ColorPaletteTable.Entry> { [7] = new(new Color(1, 2, 3, 255), default, default, 0, 0) },
            }));
        test.SetTable(new ItemOptionPickTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>>()));
        test.SetTable(new ItemOptionConstantTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>>()));
        test.SetTable(new ItemOptionStaticTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.SetTable(new ItemOptionRandomTable(new Dictionary<int, IReadOnlyDictionary<int, ItemOption>>()));
        test.Register(row ?? Row());
        worn = test.Store(TestGameSession.Metadata(Hair, EquipSlot.HR), 1, ItemGroup.Outfit, EquipSlot.HR);
        hat = test.Store(TestGameSession.Metadata(Hat, EquipSlot.CP), 1, ItemGroup.Gear, EquipSlot.CP);
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        session.Beauty = new BeautyManager(session);
        worn = session.Item.Equips.Get(worn.Uid)!; // the session's own copies
        hat = session.Item.Equips.Get(hat.Uid)!;
        worn.Appearance = new HairAppearance(EquipColor.None, 1f, frontLength: 1f);
        var fee = new BeautyShopCostMetadata(currency, 1000, string.Empty, 0);
        BeautyShopItem[] items = rows ? [new BeautyShopItem(Other, fee, 1, 0, 0, level, default)] : [];
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(504, category, 0, fee, fee, false, false, 0, 0, coupon, items, []), items) { Type = type };
        session.Currency.Meso = 5000;
        test.TakeSent();
    }

    private static ItemMetadata Row(Gender gender = Gender.All) =>
        TestGameSession.Metadata(Other, EquipSlot.HR, gender) with { DefaultHairs = [new DefaultHairMetadata(MinScale: 0.5f, MaxScale: 1f)] };

    private void Send(Action<ByteWriter> write) => new BeautyHandler {
        ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!, ServerTableMetadata = test.ServerTableMetadata,
    }.Handle(session, TestGameSession.Packet(write));

    // Beauty 3: the shop, the voucher flag, the item, the shop-open value, then its look.
    private void Buy(int item = Other, bool voucher = false) => Send(writer => {
        writer.WriteByte(3);
        writer.WriteByte();
        writer.WriteBool(voucher);
        writer.WriteInt(item);
        if (!ClientVersion.IsGms2) writer.WriteLong();
        writer.WriteClass<ItemAppearance>(new HairAppearance(EquipColor.None, 1f, frontLength: 1f));
    });

    // Beauty 5: the shop, no voucher, the worn item's uid, then its new look.
    private void Edit(long uid, ItemAppearance look) => Send(writer => {
        writer.WriteByte(5);
        writer.WriteByte();
        writer.WriteBool(false);
        writer.WriteLong(uid);
        writer.WriteClass<ItemAppearance>(look);
    });

    // Beauty 6: the shop, the color, no voucher.
    private void ChangeSkin() => Send(writer => {
        writer.WriteByte(6);
        writer.WriteByte();
        writer.WriteLong(0x0102030405060708);
        writer.WriteBool(false);
    });

    // Beauty 7: the shop, no voucher, the shop-open value.
    private void Pick() => Send(writer => {
        writer.WriteByte(7);
        writer.WriteInt(504);
        writer.WriteBool(false);
        if (!ClientVersion.IsGms2) writer.WriteLong();
    });

    // Beauty 22: the entries, each the item with its new look.
    private void Dye(bool voucher, params (Item Item, ItemAppearance Look)[] entries) => Send(writer => {
        writer.WriteByte(22);
        writer.WriteByte((byte) entries.Length);
        foreach ((Item item, ItemAppearance look) in entries) {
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

    private BeautyError[] Answers() => test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Beauty && packet[2] == 8)
        .Select(packet => (BeautyError) BitConverter.ToInt32(packet, 3)).ToArray();

    private static readonly BeautyError[] Code = [BeautyError.s_beauty_msg_error_code], None = [BeautyError.none], Lack = [BeautyError.lack_currency];

    [Test]
    public void ANewItemTheShopDoesNotSell() {
        Start();
        Buy(Other + 1);
        Assert.That(Answers(), Is.EqualTo(Code));
    }

    [Test]
    public void ANewItemStillLocked() {
        Start(level: 60);
        session.Player.Value.Character.Level = 59;
        Buy();
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)));
    }

    [KmsClientOnly]
    [Test]
    public void ANewItemTheCharacterCannotWear() {
        Start(row: Row(Gender.Female));
        session.Player.Value.Character.Gender = Gender.Male;
        Buy();
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, None)), "its box has the text");
    }

    [Test]
    public void ANewItemNotStored() {
        Start();
        test.FailSave = _ => true;
        Buy();
        test.FailSave = null;
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)));
    }

    [KmsClientOnly]
    [TestCase(ItemTag.beauty_hair, BeautyError.none)]
    [TestCase(ItemTag.None, BeautyError.s_beauty_msg_error_code)]
    public void ANewItemForAVoucherNotHeld(ItemTag coupon, BeautyError answer) {
        Start(coupon: coupon);
        Buy(voucher: true);
        Assert.That(Answers(), Is.EqualTo(new[] { answer }));
    }

    [Test]
    public void AnEditOfAnItemNoLongerWorn() {
        Start();
        Edit(worn.Uid + 1000, worn.Appearance!);
        Assert.That(Answers(), Is.EqualTo(Code));
    }

    [Test]
    public void AnEditWithAValueThatIsNoNumber() {
        Start();
        Edit(worn.Uid, new HairAppearance(EquipColor.None, float.NaN));
        Assert.That(Answers(), Is.EqualTo(Code));
    }

    [Test]
    public void AnEditNotStored() {
        Start();
        test.FailSave = _ => true;
        Edit(worn.Uid, new HairAppearance(EquipColor.None, 0.5f));
        test.FailSave = null;
        Assert.That((session.Item.Equips.Get(EquipSlot.HR)?.Uid, Answers()), Is.EqualTo((worn.Uid, Code)));
    }

    // The mirror's dialog does not wait, and an error would open a box in it.
    [Test]
    public void AHatNoLongerWorn_InTheMirror_HasNoAnswer() {
        Start(BeautyShopCategory.Mirror, BeautyShopType.Modify);
        Edit(hat.Uid + 1000, new CapAppearance(default));
        Assert.That(test.TakeSent(), Is.Empty);
    }

    [Test]
    public void ASkinColorNotStored() {
        Start(BeautyShopCategory.Skin, BeautyShopType.Modify);
        test.FailSave = _ => true;
        ChangeSkin();
        test.FailSave = null;
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)));
    }

    // The window takes the lack text from the currency of the fee it shows.
    [Test]
    public void AFeeInRedMeretsNotHeld() {
        Start(currency: ShopCurrencyType.GameMeret);
        Buy();
        Assert.That(Answers(), Is.EqualTo(Lack));
    }

    [TestCase("no rows")]
    [TestCase("no default hair")]
    [TestCase("no palette")]
    [TestCase("no worn hair")]
    [TestCase("not stored")]
    public void ARandomHairThatCannotBeMade(string why) {
        Start(type: BeautyShopType.Random, rows: why != "no rows", palette: why != "no palette", row: why == "no default hair" ? Row() with { DefaultHairs = [] } : null);
        if (why == "no worn hair") {
            Assert.That(session.Item.Equips.Unequip(worn.Uid), Is.True);
            test.TakeSent();
        }
        test.FailSave = why == "not stored" ? _ => true : null;
        Pick();
        test.FailSave = null;
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)));
    }

    // The index stored with a random hair's color is the row's own number: the palette here has the one row 7.
    [Test]
    public void ARandomHairHasTheNumberOfItsColor() {
        Start(type: BeautyShopType.Random);
        Pick();
        Assert.That(session.Item.Equips.Get(EquipSlot.HR)?.Id, Is.EqualTo(Other));
        Assert.That(session.Item.Equips.Get(EquipSlot.HR)?.Appearance?.Color, Is.EqualTo(new EquipColor(new Color(1, 2, 3, 255), default, default, Constant.HairPaletteId, 7)));
    }

    [TestCase(true, ShopCurrencyType.Meso)]
    [TestCase(false, ShopCurrencyType.GameMeret)]
    public void ADyeNotPaid_HasOneAnswer(bool voucher, ShopCurrencyType currency) {
        Start(BeautyShopCategory.Dye, BeautyShopType.Modify, currency: currency, coupon: ItemTag.beauty_hair);
        Dye(voucher, (hat, new CapAppearance(new EquipColor(new Color(9, 9, 9, 255)))));
        Assert.That(Answers(), Is.EqualTo(Lack));
    }

    // A request of another window than the open shop's.
    [TestCase(BeautyShopType.Random)]
    [TestCase(BeautyShopType.Save)]
    public void ANewItemOrAnEditInAShopOfAnotherType(BeautyShopType type) {
        Start(type: type);
        Buy();
        Assert.That(Answers(), Is.EqualTo(Code), "new item");
        Edit(worn.Uid, new HairAppearance(EquipColor.None, 0.5f));
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)), "edit");
    }

    [Test]
    public void AnEditOfAnItemOfAnotherKindOfShop() {
        Start(BeautyShopCategory.Face, BeautyShopType.Modify);
        Edit(worn.Uid, new HairAppearance(EquipColor.None, 0.5f));
        Assert.That(Answers(), Is.EqualTo(Code));
    }

    [Test]
    public void ASkinColorInAnotherShop() {
        Start();
        ChangeSkin();
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)));
    }

    [Test]
    public void ARandomHairInAStyleShop() {
        Start();
        Pick();
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, Code)));
    }

    [Test]
    public void ARequestWithNoShopOpen() {
        Start();
        session.BeautyShop = null;
        Buy();
        Assert.That(Answers(), Is.EqualTo(Code), "new item");
        Edit(worn.Uid, new HairAppearance(EquipColor.None, 0.5f));
        Assert.That(Answers(), Is.EqualTo(Code), "edit");
        ChangeSkin();
        Assert.That(Answers(), Is.EqualTo(Code), "skin color");
        Pick();
        Assert.That(Answers(), Is.EqualTo(Code), "random hair");
    }

    // The keep or return box does not wait for an answer.
    [TestCase((byte) 0)]
    [TestCase((byte) 2)]
    public void AKeepOrReturnWithNoPickWaiting_HasNoAnswer(byte slot) {
        Start(type: BeautyShopType.Random);
        Send(writer => {
            writer.WriteByte(12);
            writer.WriteByte(slot);
        });
        Assert.That(test.TakeSent(), Is.Empty);
    }

    private static readonly BeautyError[] TwoColors = [BeautyError.s_beauty_msg_error_color, BeautyError.s_beauty_msg_error_color];

    [KmsClientOnly]
    [Test]
    public void DyesInAnotherShop_HaveOneAnswerEach() {
        Start();
        var look = new CapAppearance(new EquipColor(new Color(9, 9, 9, 255)));
        Dye(false, (hat, look), (hat, look));
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, TwoColors)));
    }

    // An item the server does not know has no known length: the entry after it is not read, but answered.
    [KmsClientOnly]
    [Test]
    public void DyesAfterAnUnknownItem_HaveOneAnswerEach() {
        Start(BeautyShopCategory.Dye, BeautyShopType.Modify);
        var look = new CapAppearance(new EquipColor(new Color(9, 9, 9, 255)));
        Dye(false, (new Item(TestGameSession.Metadata(Hat + 1, EquipSlot.CP)), look), (hat, look));
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((5000L, TwoColors)));
    }

    [KmsClientOnly]
    [Test]
    public void EmptyDyes_HaveOneAnswerEach() {
        Start(BeautyShopCategory.Dye, BeautyShopType.Modify);
        Send(writer => {
            writer.WriteByte(22);
            writer.WriteByte(2);
            writer.WriteBool(false);
            writer.WriteBool(false);
        });
        Assert.That(Answers(), Is.EqualTo(TwoColors));
    }

    // A dye gave a worn hair a plain color in place of its look, without its lengths and places. The entry after it is read
    // from its own first byte.
    [KmsClientOnly]
    [Test]
    public void AHairIsNotDyed_AndTheNextEntryIs() {
        Start(BeautyShopCategory.Dye, BeautyShopType.Modify);
        ItemAppearance before = worn.Appearance!;
        var color = new EquipColor(new Color(9, 9, 9, 255));

        Dye(false, (worn, new ItemAppearance(color)), (hat, new CapAppearance(color)));

        Assert.That(worn.Appearance, Is.SameAs(before));
        Assert.That(hat.Appearance?.Color, Is.EqualTo(color));
        Assert.That((session.Currency.Meso, Answers()), Is.EqualTo((4000L, new[] { BeautyError.s_beauty_msg_error_color })));
    }
}
