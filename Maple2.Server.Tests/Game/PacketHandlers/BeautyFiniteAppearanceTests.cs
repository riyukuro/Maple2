using System;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The lengths and positions of an appearance the beauty dialogs send are finite numbers. One that is not is refused:
// the item keeps its appearance and nothing is paid.
public class BeautyFiniteAppearanceTests {
    private const int Hat = 11300005;
    private const int Hair = 10200001;
    private static readonly Vector3 Bad = new(0, float.NaN, 0);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private Item worn = null!;

    private void Start(int itemId, EquipSlot slot, BeautyShopCategory category, BeautyShopType type) {
        test = new TestGameSession();
        worn = test.Store(TestGameSession.Metadata(itemId, slot), 1, slot == EquipSlot.HR ? ItemGroup.Outfit : ItemGroup.Gear, slot);
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        worn = session.Item.Equips.Get(worn.Uid)!; // the session's own copy
        var fee = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 1000, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(506, category, 0, fee, fee, false, false, 0, 0, ItemTag.None, [], []), []) { Type = type };
        session.Currency.Meso = 5000;
        test.TakeSent();
    }

    private void Send(Action<ByteWriter> write) {
        new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        }.Handle(session, TestGameSession.Packet(write));
    }

    // Beauty 5: the shop, no voucher, the worn item's uid, then its new appearance.
    private void Edit(ItemAppearance appearance) => Send(writer => {
        writer.WriteByte(5);
        writer.WriteByte();
        writer.WriteBool(false);
        writer.WriteLong(worn.Uid);
        writer.WriteClass<ItemAppearance>(appearance);
    });

    [TestCase(true)]
    [TestCase(false)]
    public void AHatMovedInTheMirror(bool finite) {
        Start(Hat, EquipSlot.CP, BeautyShopCategory.Mirror, BeautyShopType.Modify);
        ItemAppearance? before = worn.Appearance;

        Edit(new CapAppearance(default, position3: finite ? Vector3.One : Bad));

        Assert.That(ReferenceEquals(worn.Appearance, before), Is.EqualTo(!finite));
        Assert.That(test.TakeSent(), Has.Count.EqualTo(1), "the hat as it is now");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AHatDyed(bool finite) {
        Start(Hat, EquipSlot.CP, BeautyShopCategory.Dye, BeautyShopType.Modify);
        ItemAppearance? before = worn.Appearance;

        Send(writer => {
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
            writer.WriteClass<CapAppearance>(new CapAppearance(default, unknown: finite ? 1 : float.PositiveInfinity));
        });

        byte[] error = BeautyPacket.Error(BeautyError.s_beauty_msg_error_color).ToArray();
        Assert.That(ReferenceEquals(worn.Appearance, before), Is.EqualTo(!finite));
        Assert.That(session.Currency.Meso, Is.EqualTo(finite ? 4000 : 5000));
        Assert.That(test.TakeSent().Count(packet => packet.SequenceEqual(error)), Is.EqualTo(finite ? 0 : 1), "one answer for the entry");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void AHairEdit(bool finite) {
        Start(Hair, EquipSlot.HR, BeautyShopCategory.Hair, BeautyShopType.Default);

        Edit(new HairAppearance(worn.Appearance?.Color ?? default, backLength: finite ? 0.5f : float.NaN));

        Assert.That(session.Item.Equips.Get(EquipSlot.HR)?.Uid == worn.Uid, Is.EqualTo(!finite));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000), "a crop is free");
    }

    [Test]
    public void EveryValueIsChecked() {
        EquipColor color = default;
        ItemAppearance[] bad = [
            new HairAppearance(color, backLength: float.NaN), new HairAppearance(color, backPosition1: Bad), new HairAppearance(color, backPosition2: Bad),
            new HairAppearance(color, frontLength: float.NaN), new HairAppearance(color, frontPosition1: Bad), new HairAppearance(color, frontPosition2: Bad),
            new DecalAppearance(color, position1: float.NaN), new DecalAppearance(color, position2: float.NaN),
            new DecalAppearance(color, position3: float.NaN), new DecalAppearance(color, position4: float.NaN),
            new CapAppearance(color, position1: Bad), new CapAppearance(color, position2: Bad), new CapAppearance(color, position3: Bad),
            new CapAppearance(color, position4: Bad), new CapAppearance(color, unknown: float.NaN),
        ];
        Assert.That(bad.Select(appearance => appearance.HasFiniteValues()), Is.All.False);
        ItemAppearance[] good = [new ItemAppearance(color), new HairAppearance(color, 1), new DecalAppearance(color, 1), new CapAppearance(color, Vector3.One)];
        Assert.That(good.Select(appearance => appearance.HasFiniteValues()), Is.All.True);
    }
}
