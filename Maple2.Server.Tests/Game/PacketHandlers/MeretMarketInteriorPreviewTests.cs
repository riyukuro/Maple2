using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Tools;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Meret Market test interior-package row (Target.CashTestCatalog, off by default): a real 593xxxxx UGCMapPackage
// item on the Premium Lifestyle tab (40600) so ASMeratMarketProduct sets showPreview=true (asitemslot.cpp:2027)
// and UIMeratMarketDialog::OnClickPreview opens UIInteriorPreviewDialog (uimeratmarketdialog.cpp:4035-4039).
[NonParallelizable]
public class MeretMarketInteriorPreviewTests {
    private const int InteriorPreviewProductId = 90000008;
    private const int InteriorPreviewItemId = 59300001;
    private const int LifestyleTabId = (int) MeretMarketCategory.Lifestyle;
    private const int Town = 90000100;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new MeretMarketCategoryTable(new Dictionary<int, IReadOnlyDictionary<int, MeretMarketCategoryTable.Tab>> {
            [(int) MeretMarketSection.Premium] = new Dictionary<int, MeretMarketCategoryTable.Tab> {
                [LifestyleTabId] = new([], false, false, []),
            },
        }));
        test.Register(TestGameSession.Metadata(
            InteriorPreviewItemId,
            slotMax: 999,
            function: new ItemMetadataFunction(ItemFunction.UGCMapPackage, "UGCMapPackage", "59300001", false)));
        test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        SetMarket();
        Target.CashTestCatalog = false;
        CashTestCatalog.ResetStock();
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        Target.CashTestCatalog = false;
        CashTestCatalog.ResetStock();
    }

    private void SetMarket(params MeretMarketItemMetadata[] rows) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        typeof(Maple2.Server.Game.GameServer).GetField("bannerCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, ImmutableList<SystemBanner>.Empty);
        var table = new MeretMarketTable(rows.ToDictionary(row => row.Id));
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(table, id => session.ItemMetadata.TryGet(id, out ItemMetadata? item) ? item : null));
    }

    private MeretMarketHandler Handler() => new() {
        TableMetadata = test.TableMetadata,
        ServerTableMetadata = test.ServerTableMetadata,
        BanWordStorage = null!,
    };

    private List<byte[]> SendMarket(Action<ByteWriter> write) {
        test.TakeSent();
        Handler().Handle(session, TestGameSession.Packet(write));
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.MeretMarket).ToList();
    }

    private List<byte[]> SearchPremiumLifestyle() => SendMarket(writer => {
        writer.WriteByte(104); // Command.Search
        writer.WriteInt(LifestyleTabId);
        writer.Write<GenderFilterFlag>(GenderFilterFlag.All);
        writer.Write<JobFilterFlag>((JobFilterFlag) ~0);
        writer.Write<MeretMarketSort>(MeretMarketSort.MostPopularPremium);
        writer.WriteUnicodeString(string.Empty);
        writer.WriteInt(1); // StartPage
        writer.WriteInt(1); // Page
        writer.WriteByte(1); // premium
        writer.WriteByte(0);
        writer.WriteByte(18); // ItemsPerPage
        writer.WriteByte(1); // section 1 = Premium
    });

    private List<byte[]> FindPremiumById(int productId) => SendMarket(writer => {
        writer.WriteByte(29); // Command.FindItem
        writer.WriteBool(true); // premium
        writer.WriteLong(productId);
        writer.WriteBool(false); // not blueprint dialog
    });

    [Test]
    public void CatalogOff_LifestyleSearchAndFindReturnNothing() {
        Target.CashTestCatalog = false;

        byte[] searchReply = SearchPremiumLifestyle().Single();
        var reader = new ByteReader(searchReply, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.MeretMarket));
        Assert.That(reader.ReadByte(), Is.EqualTo(0x1B)); // LoadItems
        Assert.That(reader.ReadInt(), Is.EqualTo(0)); // item count
        Assert.That(reader.ReadInt(), Is.EqualTo(0)); // totalItems
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // page
        Assert.That(reader.Available, Is.EqualTo(0));

        Assert.That(FindPremiumById(InteriorPreviewProductId), Is.Empty);
    }

    [Test]
    public void CatalogOn_LifestyleSearchCarriesUgcMapPackageRowForShowPreview() {
        Target.CashTestCatalog = true;

        byte[] searchReply = SearchPremiumLifestyle().Single();
        var reader = new ByteReader(searchReply, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.MeretMarket));
        Assert.That(reader.ReadByte(), Is.EqualTo(0x1B)); // LoadItems
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // item count
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // totalItems
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // page

        // WriteMarketItem + PremiumMarketItem.WriteTo (CDBPremiumProduct::Read, meratmarketbasketinfo.cpp)
        Assert.That(reader.ReadBool(), Is.True); // entry present
        Assert.That(reader.ReadBool(), Is.False); // isUgc == false -> Premium
        Assert.That(reader.ReadInt(), Is.EqualTo(InteriorPreviewProductId));
        Assert.That(reader.ReadLong(), Is.EqualTo(0L));
        Assert.That(reader.ReadInt(), Is.EqualTo(InteriorPreviewProductId));
        reader.ReadByte();
        reader.ReadUnicodeString(); // Name
        Assert.That(reader.ReadByte(), Is.EqualTo(1)); // ProductType = 1 (standard premium)
        Assert.That(reader.ReadInt(), Is.EqualTo(0)); // ParentId
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadByte();
        Assert.That(reader.Read<MeretMarketItemSaleTag>(), Is.EqualTo(MeretMarketItemSaleTag.None));
        Assert.That(reader.Read<MeretMarketCurrencyType>(), Is.EqualTo(MeretMarketCurrencyType.Meret));
        long price = reader.ReadLong();
        long salePrice = reader.ReadLong();
        Assert.That(price, Is.GreaterThan(0));
        Assert.That(salePrice, Is.EqualTo(price));
        reader.ReadBool(); // Giftable
        long start = reader.ReadLong();
        long end = reader.ReadLong();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.That(start, Is.LessThanOrEqualTo(now));
        Assert.That(end, Is.GreaterThan(now));
        reader.ReadInt();
        reader.ReadInt();
        reader.ReadByte(); // buy-limit scope
        reader.ReadInt(); // buy-limit count
        reader.ReadByte(); // buy-limit reset type
        reader.ReadShort(); // RequireMinLevel
        reader.ReadShort(); // RequireMaxLevel
        Assert.That(reader.Read<JobFilterFlag>(), Is.EqualTo((JobFilterFlag) ~0));
        int itemId = reader.ReadInt();
        Assert.That(itemId, Is.EqualTo(InteriorPreviewItemId));
        Assert.That(session.ItemMetadata.TryGet(itemId, out ItemMetadata? meta), Is.True);
        Assert.That(meta!.Function?.Name, Is.EqualTo("UGCMapPackage"));
        Assert.That(reader.ReadByte(), Is.EqualTo(1)); // Rarity
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // Quantity
        reader.ReadInt(); // DurationInDays
        reader.ReadInt(); // BonusQuantity
        Assert.That(reader.ReadInt(), Is.EqualTo(LifestyleTabId)); // TabId
        reader.ReadInt();
        reader.ReadByte();
        reader.Read<MeretMarketBannerTag>();
        reader.ReadString(); // Banner
        reader.ReadString();
        reader.ReadByte();
        reader.ReadByte();
        reader.ReadInt();
        reader.ReadByte();
        reader.ReadInt(); // RequireAchievementId
        reader.ReadInt(); // RequireAchievementRank
        reader.ReadInt();
        reader.ReadBool(); // PcCafe
        reader.ReadByte();
        reader.ReadInt();
        // PromoData present
        Assert.That(reader.ReadBool(), Is.True);
        reader.ReadUnicodeString(); // PromoName
        reader.ReadLong(); // PromoStartTime
        reader.ReadLong(); // PromoEndTime
        reader.ReadByte();
        if (!ClientVersion.IsGms2) reader.ReadUnicodeString();
        reader.ReadBool(); // ShowSaleTime
        reader.ReadInt(); // buy count
        Assert.That(reader.ReadByte(), Is.EqualTo(0)); // type-1 sub-product count
        Assert.That(reader.Available, Is.EqualTo(0));
    }

    [Test]
    public void CatalogOn_FindItemReturnsInteriorPreviewRowAndDoesNotDuplicateTableRow() {
        Target.CashTestCatalog = true;

        byte[] findReply = FindPremiumById(InteriorPreviewProductId).Single();
        var reader = new ByteReader(findReply, 0);
        Assert.That(reader.Read<SendOp>(), Is.EqualTo(SendOp.MeretMarket));
        Assert.That(reader.ReadByte(), Is.EqualTo(0x1B)); // LoadItems
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // item count
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // totalItems
        Assert.That(reader.ReadInt(), Is.EqualTo(1)); // page
        Assert.That(reader.ReadBool(), Is.True); // entry present
        Assert.That(reader.ReadBool(), Is.False);
        Assert.That(reader.ReadInt(), Is.EqualTo(InteriorPreviewProductId));

        // Existing table row with the same id is not duplicated.
        SetMarket(CashTestCatalog.InteriorPreviewProduct);
        byte[] dedupReply = SearchPremiumLifestyle().Single();
        var dedupReader = new ByteReader(dedupReply, 0);
        dedupReader.Read<SendOp>();
        dedupReader.ReadByte();
        Assert.That(dedupReader.ReadInt(), Is.EqualTo(1));
    }
}
