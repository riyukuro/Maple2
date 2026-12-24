using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A skin color change (Beauty 6) takes the shop's recolor fee. It took the style fee: the KR skin shop 501 has none
// and a recolor fee of 150 merets, so the change was free.
public class BeautySkinFeeTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    private static readonly SkinColor Skin = new(new Color(10, 20, 30, 255));

    private void Change(BeautyShopCategory category, SkinColor? sent = null, SkinColor? worn = null, bool clientRows = false) {
        test = new TestGameSession();
        if (clientRows) {
            test.SetTable(Palettes);
            test.Register(TestGameSession.Metadata(LookRules.SkinItemId) with { Customize = new ItemMetadataCustomize(Palette, 0) });
        }
        test.Start();
        test.EnterMap(TestGameSession.Map(2000062));
        var style = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 1000, string.Empty, 0);
        var color = new BeautyShopCostMetadata(ShopCurrencyType.Meso, 300, string.Empty, 0);
        session.BeautyShop = new BeautyShop(new BeautyShopMetadata(501, category, 0, style, color, false, false, 0, 0, ItemTag.None, [], []), []) {
            Type = category == BeautyShopCategory.Skin ? BeautyShopType.Modify : BeautyShopType.Default,
        };
        session.Currency.Meso = 5000;
        SkinColor skin = sent ?? Skin;
        if (worn is { } old) {
            session.Player.Value.Character.SkinColor = old;
        }
        test.TakeSent();

        new BeautyHandler {
            ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata, NpcMetadata = null!,
            ServerTableMetadata = test.ServerTableMetadata,
        }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(6);
            writer.WriteByte(0);
            writer.Write<SkinColor>(skin);
            writer.WriteBool(false);
        }));
    }

    [Test]
    public void ASkinChangeTakesTheRecolorFee() {
        Change(BeautyShopCategory.Skin);

        Assert.That((session.Player.Value.Character.SkinColor, session.Currency.Meso), Is.EqualTo((Skin, 4700L)));
    }

    // The skin page is the skin shop's: another shop's recolor fee (the KR makeup shop 505: 20 merets, the skin shop
    // 501: 150) does not pay a skin color.
    [TestCase(BeautyShopCategory.Makeup)]
    [TestCase(BeautyShopCategory.Hair)]
    [TestCase(BeautyShopCategory.Dye)]
    public void ASkinChangeOutsideTheSkinShopIsRefused(BeautyShopCategory category) {
        Change(category);

        Assert.That((session.Player.Value.Character.SkinColor, session.Currency.Meso), Is.Not.EqualTo((Skin, 4700L)));
        Assert.That(session.Currency.Meso, Is.EqualTo(5000L));
    }

    private const int Palette = 9001;
    private static readonly Color Light = new(200, 210, 220, 255), Shade = new(100, 110, 120, 255), Strange = new(1, 200, 3, 255);
    private static readonly ColorPaletteTable Palettes = new(new Dictionary<int, IReadOnlyDictionary<int, ColorPaletteTable.Entry>> {
        [Palette] = new Dictionary<int, ColorPaletteTable.Entry> { [0] = new(Skin.Primary, Skin.Secondary, default, 0, 0), [1] = new(Light, Shade, default, 0, 0) },
    }) { ClientRows = true };

    private static IEnumerable<TestCaseData> Colors() {
        yield return new TestCaseData(new SkinColor(Light, Shade), true).SetArgDisplayNames("a row");
        yield return new TestCaseData(new SkinColor(new Color(201, 209, 220, 0), Shade), true).SetArgDisplayNames("a row, rounded by the client");
        yield return new TestCaseData(new SkinColor(Light, Light), false).SetArgDisplayNames("another second color");
        yield return new TestCaseData(new SkinColor(Light, Skin.Secondary), false).SetArgDisplayNames("colors of two rows");
        yield return new TestCaseData(new SkinColor(Strange, Strange), false).SetArgDisplayNames("no row");
    }

    // The skin page shows the rows of the skin item's palette and mixes no color: another one is refused before the fee.
    [TestCaseSource(nameof(Colors))]
    public void ASkinColorIsARowOfThePalette(SkinColor sent, bool offered) {
        Change(BeautyShopCategory.Skin, sent, Skin, clientRows: true);

        byte[] error = BeautyPacket.Error(BeautyError.s_beauty_msg_error_code).ToArray();
        Assert.Multiple(() => {
            Assert.That((session.Player.Value.Character.SkinColor, session.Currency.Meso), Is.EqualTo(offered ? (sent, 4700L) : (Skin, 5000L)));
            Assert.That(test.TakeSent().Any(packet => packet.SequenceEqual(error)), Is.EqualTo(!offered));
        });
    }

    // A color the character already has stays its own.
    [Test]
    public void TheWornSkinColorPasses() {
        SkinColor worn = new(Strange, Strange);
        Change(BeautyShopCategory.Skin, worn, worn, clientRows: true);

        Assert.That((session.Player.Value.Character.SkinColor, session.Currency.Meso), Is.EqualTo((worn, 4700L)));
    }

    [Test]
    [NonParallelizable]
    public void WithTheChecksOnlyLogged_AnotherSkinColorIsTaken() {
        bool refuse = LookCheckSetting.Refuse;
        LookCheckSetting.Refuse = false;
        try {
            SkinColor sent = new(Strange, Strange);
            Change(BeautyShopCategory.Skin, sent, Skin, clientRows: true);

            Assert.That((session.Player.Value.Character.SkinColor, session.Currency.Meso), Is.EqualTo((sent, 4700L)));
        } finally {
            LookCheckSetting.Refuse = refuse;
        }
    }
}
