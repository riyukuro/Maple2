using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The beauty dialogs take only a look the client offers (LookRules): another one is refused with the color error, the
// worn item stays and nothing is paid. The items, palette and prices are made up.
public class BeautyOfferedLookTests {
    private const int Hair = 10200901, Hat = 11300905, Palette = 9001;
    private static readonly Color Red = new(0, 0, 255, 255), Blue = new(255, 0, 0, 255), Strange = new(1, 2, 3, 255);
    private static readonly EquipColor Offered = new(Red, Blue, Red, Palette, 0), Second = new(Blue, Red, Blue, Palette, 1);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item worn = null!;

    private void Start(int itemId, BeautyShopCategory category, ItemAppearance appearance) {
        test = new TestGameSession();
        test.SetTable(new ColorPaletteTable(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
            [Palette] = new Dictionary<int, ColorPaletteTable.Entry> { [0] = new(Red, Blue, Red, 0, 0), [1] = new(Blue, Red, Blue, 0, 0) },
        }) { ClientRows = true });
        ItemMetadata hair = TestGameSession.Metadata(Hair, EquipSlot.HR) with {
            Customize = new ItemMetadataCustomize(Palette, 0) {
                Look = new ItemMetadataLook(Palette, false) { Hair = new HairLook([new LookSize(0.5f, 1f, [1f])], [], false) },
            },
        };
        ItemMetadata hat = TestGameSession.Metadata(Hat, EquipSlot.CP) with {
            Customize = new ItemMetadataCustomize(Palette, 0) {
                Look = new ItemMetadataLook(Palette, false) { Cap = new CapLook(null, [], [], new Vector3(0, 0, -180), new Vector3(0, 0, 180), false) },
            },
        };
        test.Register(hair, hat);
        worn = test.Store(itemId == Hair ? hair : hat, 1, itemId == Hair ? ItemGroup.Outfit : ItemGroup.Gear, itemId == Hair ? EquipSlot.HR : EquipSlot.CP);
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        worn = session.Item.Equips.Get(worn.Uid)!; // the session's own copy
        worn.Appearance = appearance;
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 1000, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(504, category, 0, fee, fee, false, false, 0, 0, ItemTag.None, [], []),
            [new BeautyShopItem(Hair, fee, 1, 0, 0, 0, default)]) {
            Type = category is BeautyShopCategory.Dye or BeautyShopCategory.Mirror ? BeautyShopType.Modify : BeautyShopType.Default,
        };
        session.Currency.Meso = 5000;
        test.TakeSent();
    }

    private void Send(Action<ByteWriter> write) {
        new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        }.Handle(session, TestGameSession.Packet(write));
    }

    // Beauty 3: the shop, no voucher, the item, the shop-open value, then its look.
    private void Buy(ItemAppearance look) => Send(writer => {
        writer.WriteByte(3);
        writer.WriteByte();
        writer.WriteBool(false);
        writer.WriteInt(Hair);
        if (!ClientVersion.IsGms2) writer.WriteLong();
        writer.WriteClass<ItemAppearance>(look);
    });

    // Beauty 5: the shop, no voucher, the worn item's uid, then its new look.
    private void Edit(ItemAppearance look) => Send(writer => {
        writer.WriteByte(5);
        writer.WriteByte();
        writer.WriteBool(false);
        writer.WriteLong(worn.Uid);
        writer.WriteClass<ItemAppearance>(look);
    });

    // Beauty 22, one entry: the worn hat dyed.
    private void Dye(CapAppearance look) => Send(writer => {
        writer.WriteByte(22);
        writer.WriteByte(1);
        writer.WriteBool(true);
        writer.WriteByte();
        writer.WriteBool(false);
        writer.WriteByte();
        writer.WriteInt();
        writer.WriteLong();
        writer.WriteLong(worn.Uid);
        writer.WriteInt(Hat);
        writer.WriteClass<CapAppearance>(look);
    });

    private bool SentColorError() {
        byte[] expected = BeautyPacket.Error(BeautyError.s_beauty_msg_error_color).ToArray();
        return test.TakeSent().Any(packet => packet.SequenceEqual(expected));
    }

    private static IEnumerable<TestCaseData> Hairs() {
        yield return new TestCaseData(new HairAppearance(Second, 0.5f, frontLength: 1f), true).SetArgDisplayNames("offered");
        yield return new TestCaseData(new HairAppearance(Second, 3f, frontLength: 1f), false).SetArgDisplayNames("too long");
        yield return new TestCaseData(new HairAppearance(Second, 0.5f, new Vector3(0, 0, 40), default, 1f), false).SetArgDisplayNames("moved");
        yield return new TestCaseData(new HairAppearance(new EquipColor(Strange, Red, Blue, Palette, 1), 1f, frontLength: 1f), false).SetArgDisplayNames("not the row's color");
        yield return new TestCaseData(new HairAppearance(new EquipColor(Strange, Red, Strange, 0), 1f, frontLength: 1f), false).SetArgDisplayNames("mixed");
    }

    [TestCaseSource(nameof(Hairs))]
    public void ANewHair(HairAppearance look, bool offered) {
        Start(Hair, BeautyShopCategory.Hair, new HairAppearance(Offered, 1f, frontLength: 1f));

        Buy(look);

        Assert.That((session.Item.Equips.Get(EquipSlot.HR)?.Uid == worn.Uid, session.Currency.Meso, SentColorError()),
            Is.EqualTo(offered ? (false, 4000L, false) : (true, 5000L, true)));
    }

    [TestCaseSource(nameof(Hairs))]
    public void AnEditedHair(HairAppearance look, bool offered) {
        Start(Hair, BeautyShopCategory.Hair, new HairAppearance(Offered, 1f, frontLength: 1f));

        Edit(look);

        Assert.That((session.Item.Equips.Get(EquipSlot.HR)?.Uid == worn.Uid, session.Currency.Meso, SentColorError()),
            Is.EqualTo(offered ? (false, 4000L, false) : (true, 5000L, true)));
    }

    // A color and size from before the check stay: only the changed size is looked at.
    [Test]
    public void AnOldHair_KeepsItsColorThroughAnEdit() {
        var old = new EquipColor(Strange, Strange, Strange, 77, 5);
        Start(Hair, BeautyShopCategory.Hair, new HairAppearance(old, 3f));

        Edit(new HairAppearance(old, 0.6f));

        Assert.That(((session.Item.Equips.Get(EquipSlot.HR)?.Appearance as HairAppearance)?.BackLength, session.Currency.Meso, SentColorError()),
            Is.EqualTo((0.6f, 5000L, false)));
    }

    // The window keeps the palette of the item worn when it opened for every item it shows after.
    [TestCase(true)]
    [TestCase(false)]
    public void ANewHair_InAColorOfTheWornHairsPalette(bool worn) {
        const int palette = 9002;
        Start(Hair, BeautyShopCategory.Hair, new HairAppearance(EquipColor.None, 1f, frontLength: 1f));
        Item current = session.Item.Equips.Get(EquipSlot.HR)!;
        test.SetTable(new ColorPaletteTable(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
            [palette] = new Dictionary<int, ColorPaletteTable.Entry> { [0] = new(Red, Blue, Red, 0, 0) },
        }) { ClientRows = true });
        if (worn) {
            ItemMetadata other = TestGameSession.Metadata(Hair + 1, EquipSlot.HR) with {
                Customize = new ItemMetadataCustomize(palette, 0) { Look = new ItemMetadataLook(palette, false) { Hair = new HairLook([], [], false) } },
            };
            typeof(Item).GetField("Metadata")!.SetValue(current, other);
        }

        Buy(new HairAppearance(new EquipColor(Red, Blue, Red, palette, 0), 1f, frontLength: 1f));

        Assert.That((session.Item.Equips.Get(EquipSlot.HR)?.Uid != current.Uid, SentColorError()), Is.EqualTo((worn, !worn)));
    }

    // The mirror places a hat for nothing: the color the packet carries is not taken.
    [Test]
    public void AHatMovedInTheMirror_KeepsItsColor() {
        Start(Hat, BeautyShopCategory.Mirror, new CapAppearance(Offered, unknown: 1f));

        Edit(new CapAppearance(Second, position4: new Vector3(0, 0, 90), unknown: 1f));

        var hat = (CapAppearance) worn.Appearance!;
        Assert.That((hat.Color, hat.Position4), Is.EqualTo((Offered, new Vector3(0, 0, 90))));
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1));
    }

    [Test]
    public void AHatTurnedPastItsEnds_StaysAsItWas() {
        Start(Hat, BeautyShopCategory.Mirror, new CapAppearance(Offered, unknown: 1f));
        ItemAppearance? before = worn.Appearance;

        Edit(new CapAppearance(Offered, position4: new Vector3(30, 0, 0), unknown: 1f));

        Assert.That(worn.Appearance, Is.SameAs(before));
        // The dialog shows what it sent, so the player gets the hat as it is.
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(ItemUpdatePacket.Update(session.Player, worn).ToArray()) }));
    }

    // MS2_LOOK_CHECKS=log: a look that is not offered is taken and paid as any other, one that is no number never.
    private static void OnlyLogging(Action run) {
        bool before = LookCheckSetting.Refuse;
        try {
            LookCheckSetting.Refuse = false;
            run();
        } finally {
            LookCheckSetting.Refuse = before;
        }
    }

    [TestCaseSource(nameof(Hairs))]
    public void ANewHair_OnlyLogged(HairAppearance look, bool _) {
        Start(Hair, BeautyShopCategory.Hair, new HairAppearance(Offered, 1f, frontLength: 1f));

        OnlyLogging(() => Buy(look));

        Assert.That((session.Item.Equips.Get(EquipSlot.HR)?.Appearance?.Color, session.Currency.Meso, SentColorError()), Is.EqualTo(((EquipColor?) look.Color, 4000L, false)));
    }

    [TestCase(30f, true)]
    [TestCase(float.NaN, false)]
    public void AHatPlacedInTheMirror_OnlyLogged(float turn, bool taken) {
        Start(Hat, BeautyShopCategory.Mirror, new CapAppearance(Offered, unknown: 1f));

        OnlyLogging(() => Edit(new CapAppearance(Second, position4: new Vector3(turn, 0, 0), unknown: 1f)));

        var hat = (CapAppearance) worn.Appearance!;
        Assert.That((hat.Color, hat.Position4.X), Is.EqualTo((Offered, taken ? turn : 0f)));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void ADyedHat(bool offered) {
        Start(Hat, BeautyShopCategory.Dye, new CapAppearance(Offered, unknown: 1f));

        Dye(new CapAppearance(offered ? Second : new EquipColor(Strange, Strange, Strange, Palette, 1), unknown: 1f));

        Assert.That((worn.Appearance!.Color, session.Currency.Meso, SentColorError()), Is.EqualTo(offered ? (Second, 4000L, false) : (Offered, 5000L, true)));
    }

    [Test]
    public void ADyedHat_PlacedWhereItCannotBe_IsRefused() {
        Start(Hat, BeautyShopCategory.Dye, new CapAppearance(Offered, unknown: 1f));

        Dye(new CapAppearance(Second, position3: new Vector3(0, 0, 500), unknown: 1f));

        Assert.That((worn.Appearance!.Color, session.Currency.Meso, SentColorError()), Is.EqualTo((Offered, 5000L, true)));
    }
}
