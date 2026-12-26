using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// MeretMarket random sale (mode 114 -> reply 0x72) and the test catalog random-sale row (Target.CashTestCatalog,
// off by default). NonParallelizable: switches Target.CashTestCatalog and uses the catalog's static stock and picks.
[NonParallelizable]
public class MeretMarketRandomSaleTests {
    private const int RandomProductId = CashTestCatalog.RandomSaleProductId;
    private const int RandomItemId = 20300052;
    private const byte RandomPaybackType = 7;
    private const byte RandomDiscountType = 8;
    private const byte HomeTab = 10;
    private const int Town = 90000100;
    private static readonly DateTime FixedNow = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Local);

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private DateTime now;
    private Func<int, int>? picker;
    private long storedAtStart;

    [SetUp]
    public void SetUp() {
        now = FixedNow;
        picker = _ => 15; // entry id 16, rate 25%, effectLevel 2
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(RandomItemId, slotMax: 10));
        test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        SetMarket();
        session.Currency.Meret = 50_000;
        CashTestCatalog.ResetStock();
        storedAtStart = StoredMeret();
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
        Clock = () => now,
        RandomPicker = picker,
    };

    private List<byte[]> SendMarket(Action<ByteWriter> write) {
        test.TakeSent();
        Handler().Handle(session, TestGameSession.Packet(write));
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.MeretMarket).ToList();
    }

    private List<byte[]> RequestPick(int productId, byte type) => SendMarket(writer => {
        writer.WriteByte(114);
        writer.WriteInt(productId);
        writer.WriteByte(type);
    });

    private List<byte[]> RequestHome() => SendMarket(writer => {
        writer.WriteByte(101);
        writer.WriteByte(0);
        writer.WriteByte(HomeTab);
    });

    private (byte Sub, int Code) Buy(int premiumId, long shownPrice = 5925) {
        byte[] answer = SendMarket(writer => {
            writer.WriteByte(30);
            writer.WriteByte(0);
            writer.WriteInt(premiumId);
            writer.WriteLong(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteLong(0);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteLong(shownPrice);
            writer.WriteBool(false);
            writer.WriteByte(3);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
        }).Single();
        return (answer[2], answer[2] == 0x1F ? BitConverter.ToInt32(answer, answer.Length - 4) : 0);
    }

    private long Owned() => session.Item.Inventory.Find(RandomItemId).Sum(item => item.Amount);

    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Account.AsNoTracking().Single(row => row.Id == test.AccountId).Currency.Meret;
    }

    private int StoredItemRows() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Item.AsNoTracking().Count(row => row.OwnerId == test.CharacterId);
    }

    // Mirrors CDBPremiumProduct::Read (meratmarketbasketinfo.cpp:523-596) and CMeratMarketPremiumProduct::Read (:1127)
    // to prove the wire layout of a type 7 / 8 product inside FeaturedPremium (mode 0x65, section 0) has zero stray bytes.
    private static (int ProductId, byte ProductType, int RandomSaleId, int RandomRate, int RandomEffect, long RandomDay, int BuyCount)
        ReadFirstHomeRandomProduct(byte[] packet) {
        var r = new ByteReader(packet, 2);
        Assert.That(r.ReadByte(), Is.EqualTo(101)); // FeaturedPremium
        Assert.That(r.ReadByte(), Is.EqualTo(0));   // section 0 (Home)
        Assert.That(r.ReadByte(), Is.EqualTo(HomeTab));
        Assert.That(r.ReadByte(), Is.Zero); // home group 0
        Assert.That(r.ReadByte(), Is.Zero); // home group 1
        Assert.That(r.ReadByte(), Is.Zero); // home group 2
        Assert.That(r.ReadByte(), Is.Zero);
        byte slots = r.ReadByte();
        Assert.That(slots, Is.EqualTo(2));
        Assert.That(r.ReadBool(), Is.True);  // slot 0 exists
        Assert.That(r.ReadBool(), Is.False); // kind 0 (premium)
        int keyId = r.ReadInt();
        Assert.That(r.ReadLong(), Is.Zero);  // ugc id
        int id = r.ReadInt();
        Assert.That(id, Is.EqualTo(keyId));
        r.ReadByte();
        r.ReadUnicodeString(); // name
        byte productType = r.ReadByte();
        r.ReadInt(); // parentId
        r.ReadInt();
        r.ReadInt();
        r.ReadByte();
        r.ReadByte(); // saleTag
        r.ReadByte(); // currency
        r.ReadLong(); // price
        r.ReadLong(); // salePrice
        r.ReadBool(); // giftable
        r.ReadLong(); // saleStart
        r.ReadLong(); // saleEnd
        r.ReadInt();
        r.ReadInt();
        r.ReadByte(); // buy limit scope
        r.ReadInt();  // buy limit count
        r.ReadByte(); // buy limit reset
        r.ReadShort(); // minLevel
        r.ReadShort(); // maxLevel
        r.ReadInt();   // jobRequirement
        r.ReadInt();   // itemId
        r.ReadByte();  // rarity
        r.ReadInt();   // quantity
        r.ReadInt();   // durationInDays
        r.ReadInt();   // bonusQuantity
        r.ReadInt();   // tabId
        r.ReadInt();
        r.ReadByte();
        r.ReadInt();    // bannerTag
        r.ReadString(); // banner
        r.ReadString();
        r.ReadByte();
        r.ReadByte();
        r.ReadInt();
        r.ReadByte();
        r.ReadInt(); // achievementId
        r.ReadInt(); // achievementRank
        r.ReadInt();
        r.ReadBool(); // pcCafe
        r.ReadByte();
        r.ReadInt();
        if (r.ReadBool()) { // promoData
            r.ReadString();
            r.ReadLong();
            r.ReadLong();
        }
        r.ReadByte();
        r.ReadUnicodeString();
        r.ReadBool(); // showSaleTime
        int randomSaleId = r.ReadInt();
        int randomRate = r.ReadInt();
        int randomEffect = r.ReadInt();
        long randomDay = r.ReadLong();
        int buyCount = r.ReadInt();
        // Type 7/8 has no sub-product count byte; the next byte is slot 1's exists flag (false).
        Assert.That(r.ReadBool(), Is.False);
        Assert.That(r.Available, Is.Zero);
        return (id, productType, randomSaleId, randomRate, randomEffect, randomDay, buyCount);
    }

    // ---- off by default ----

    [Test]
    public void Off_HomeDoesNotListRow_Mode114IsSilent_BuyIsRefused() {
        byte[] home = RequestHome().Single();
        Assert.That(home[ClientVersion.IsGms2 ? 6 : 9], Is.Zero); // 0 slots

        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Is.Empty);
        Assert.That(Buy(RandomProductId), Is.EqualTo(((byte) 0x1F, MeretMarketHandler.PurchaseErrorNotSale)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
        });
    }

    // ---- mode 114 -> 0x72 and home listing wire layout ----

    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_Mode114_Replies0x72AndHomeListsRandomSaleRow() {
        Target.CashTestCatalog = true;

        byte[] homeBefore = RequestHome().Single();
        var before = ReadFirstHomeRandomProduct(homeBefore);
        Assert.That(before, Is.EqualTo((RandomProductId, RandomDiscountType, 0, 0, 0, 0L, 0)));

        byte[] reply = RequestPick(RandomProductId, RandomDiscountType).Single();
        var reader = new ByteReader(reply, 2);
        long expectedDay = new DateTimeOffset(now).ToUnixTimeSeconds();
        Assert.Multiple(() => {
            Assert.That(reader.ReadByte(), Is.EqualTo(0x72));
            Assert.That(reader.ReadInt(), Is.EqualTo(RandomProductId));
            Assert.That(reader.ReadInt(), Is.EqualTo(16));
            Assert.That(reader.ReadInt(), Is.EqualTo(25));
            Assert.That(reader.ReadByte(), Is.EqualTo((byte) 2));
            Assert.That(reader.ReadLong(), Is.EqualTo(expectedDay));
            Assert.That(reader.Available, Is.Zero);
        });

        byte[] homeAfter = RequestHome().Single();
        var after = ReadFirstHomeRandomProduct(homeAfter);
        Assert.That(after, Is.EqualTo((RandomProductId, RandomDiscountType, 16, 25, 2, expectedDay, 0)));
    }

    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_Mode114_DuplicateSameDayRefused_NextDayCreatesNewPick() {
        Target.CashTestCatalog = true;

        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));
        picker = _ => 30; // would be id 31, rate 40%, effectLevel 3 if allowed
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Is.Empty);
        Assert.That(CashTestCatalog.GetRandomSalePick(session.AccountId, RandomProductId, now)?.SaleId, Is.EqualTo(16));

        now = FixedNow.AddDays(1);
        byte[] nextDayReply = RequestPick(RandomProductId, RandomDiscountType).Single();
        var reader = new ByteReader(nextDayReply, 2);
        Assert.Multiple(() => {
            Assert.That(reader.ReadByte(), Is.EqualTo(0x72));
            Assert.That(reader.ReadInt(), Is.EqualTo(RandomProductId));
            Assert.That(reader.ReadInt(), Is.EqualTo(31));
            Assert.That(reader.ReadInt(), Is.EqualTo(40));
            Assert.That(reader.ReadByte(), Is.EqualTo((byte) 3));
            Assert.That(reader.ReadLong(), Is.EqualTo(new DateTimeOffset(now).ToUnixTimeSeconds()));
            Assert.That(reader.Available, Is.Zero);
        });
    }

    [TestCase(RandomProductId, RandomPaybackType)] // wrong type byte for type 8 row
    [TestCase(RandomProductId, (byte) 1)]          // non-random type byte
    [TestCase(99999999, RandomDiscountType)]       // unknown product
    public void On_Mode114_RefusedRequestSendsNothingAndChangesNothing(int productId, byte type) {
        Target.CashTestCatalog = true;

        Assert.That(RequestPick(productId, type), Is.Empty);
        Assert.Multiple(() => {
            Assert.That(CashTestCatalog.GetRandomSalePick(session.AccountId, RandomProductId, now), Is.Null);
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
        });
    }

    // Type 7 (random payback) payback delivery is not implemented: mode 114 sends nothing and creates no pick, and
    // buying a type 7 product refuses with PurchaseErrorNotSale (0x6A) without taking merets or giving an item.
    [Test]
    public void On_Type7Product_PickIsSilentAndBuyIsRefusedWithNoMeretsTaken() {
        const int paybackProductId = 90000099;
        SetMarket(CashTestCatalog.RandomSaleProduct with { Id = paybackProductId, ProductType = RandomPaybackType });
        picker = _ => 0;

        Assert.That(RequestPick(paybackProductId, RandomPaybackType), Is.Empty);
        Assert.That(CashTestCatalog.GetRandomSalePick(session.AccountId, paybackProductId, now), Is.Null);

        // Even if a pick already exists in memory, a type 7 buy must still refuse cleanly before taking merets.
        Assert.That(CashTestCatalog.TryCreateRandomSalePick(session.AccountId, paybackProductId, now, picker, out _), Is.True);
        Assert.That(Buy(paybackProductId), Is.EqualTo(((byte) 0x1F, MeretMarketHandler.PurchaseErrorNotSale)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
        });
    }

    // ---- purchase money and stock safety ----

    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyBeforePick_RefusedWithRandomCouponNotExist_NothingTaken() {
        Target.CashTestCatalog = true;

        Assert.That(Buy(RandomProductId), Is.EqualTo(((byte) 0x1F, MeretMarketHandler.PurchaseErrorRandomCouponNotExist)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
        });
    }

    // A pick taken at 23:59:50 expires at 00:00:05 the next day: buying refuses with 0xA3, takes nothing, leaves
    // stock untouched, and prunes the stale entry.
    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyAfterMidnightExpiry_RefusedWithRandomCouponNotExist() {
        Target.CashTestCatalog = true;
        now = new DateTime(2026, 12, 8, 23, 59, 50, DateTimeKind.Local);
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));

        now = new DateTime(2026, 12, 9, 0, 0, 5, DateTimeKind.Local);
        Assert.That(Buy(RandomProductId), Is.EqualTo(((byte) 0x1F, MeretMarketHandler.PurchaseErrorRandomCouponNotExist)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
            Assert.That(HeldPickCount(), Is.Zero);
        });
    }

    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyAfterPick_ChargesDiscountedPriceAndDeliversItem() {
        Target.CashTestCatalog = true;
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));
        long expectedPrice = 7900L * (100 - 25) / 100; // 5925

        (byte sub, int code) = Buy(RandomProductId);

        Assert.Multiple(() => {
            Assert.That((sub, code), Is.EqualTo(((byte) 0x1E, 0)));
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000 - expectedPrice));
            Assert.That(StoredMeret(), Is.EqualTo(50_000 - expectedPrice));
            Assert.That(Owned(), Is.EqualTo(1));
            Assert.That(StoredItemRows(), Is.EqualTo(1));
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal - 1));
        });
    }

    // CDBPremiumProduct::GetSalePrice (meratmarketbasketinfo.cpp:685-695) bypasses CShopEventManager for type 8:
    // a running PremiumMarketSale event must not stack onto the random discount coupon.
    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyType8DuringPremiumMarketSale_DoesNotStackEventSaleDiscount() {
        Target.CashTestCatalog = true;
        session.AddEvent(new Maple2.Model.Game.Event.GameEvent(new GameEventMetadata(
            7400, GameEventType.PremiumMarketSale, DateTime.Now.AddHours(-1), DateTime.Now.AddHours(1),
            TimeSpan.Zero, TimeSpan.Zero, [], new PremiumMarketSale(2000, [0], 100000),
            string.Empty, string.Empty, string.Empty, string.Empty)));
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1)); // rate 25%

        (byte sub, int code) = Buy(RandomProductId);

        long expectedPrice = 7900L * (100 - 25) / 100; // 5925, not 4740
        Assert.Multiple(() => {
            Assert.That((sub, code), Is.EqualTo(((byte) 0x1E, 0)));
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000 - expectedPrice));
        });
    }

    // The bill of a coupon that has changed since (here the price without it): 0x95, nothing taken, the pick kept.
    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyAtAnotherPrice_IsRefusedAndTakesNothing() {
        Target.CashTestCatalog = true;
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));

        Assert.That(Buy(RandomProductId, shownPrice: 7900), Is.EqualTo(((byte) 0x1F, MeretMarketHandler.PurchaseErrorPriceChanged)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(Owned(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
        });
        Assert.That(Buy(RandomProductId).Sub, Is.EqualTo(0x1E));
    }

    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyWithTooFewMerets_RefusedAndRestoresStock() {
        Target.CashTestCatalog = true;
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));
        session.Currency.Meret = 100;

        Assert.That(Buy(RandomProductId), Is.EqualTo(((byte) 0x1F, 0x88)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(100));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
        });
    }

    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyWhenSoldOut_RefusedAndTakesNothing() {
        Target.CashTestCatalog = true;
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));
        Assert.That(CashTestCatalog.TryReserveRandomSale(CashTestCatalog.RandomSaleLimitTotal), Is.True);

        Assert.That(Buy(RandomProductId), Is.EqualTo(((byte) 0x1F, MeretMarketHandler.PurchaseErrorSoldOut)));
        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.Zero);
        });
    }

    // Store failure: both merets and stock are restored inside TrySavePurchase's undo, before the account lock is released.
    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_BuyStoreFailure_RestoresMeretsAndStockBeforeAccountLockRelease() {
        Target.CashTestCatalog = true;
        Assert.That(RequestPick(RandomProductId, RandomDiscountType), Has.Count.EqualTo(1));
        (long Meret, int Stock)? atRelease = null;
        test.World.OnRelease = () => atRelease = (session.Currency.Meret, CashTestCatalog.RandomSaleRemaining());
        test.FailSave = _ => true;

        (byte sub, int code) = Buy(RandomProductId);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((sub, code), Is.EqualTo(((byte) 0x1F, 1)));
            Assert.That(atRelease, Is.EqualTo((50_000L, CashTestCatalog.RandomSaleLimitTotal)));
            Assert.That(session.Currency.Meret, Is.EqualTo(50_000));
            Assert.That(StoredMeret(), Is.EqualTo(storedAtStart));
            Assert.That(Owned(), Is.Zero);
            Assert.That(StoredItemRows(), Is.Zero);
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(CashTestCatalog.RandomSaleLimitTotal));
        });
    }

    // Existing DB rows serialized before ProductType existed still deserialize as type 1.
    [Test]
    public void LegacyMetadataJsonWithoutProductType_DefaultsToTypeOne() {
        string json = """
        {"Id":10000,"ParentId":0,"TabId":10,"Banner":"","BannerTag":1,"ItemId":20300052,"Rarity":1,"Quantity":1,
         "BonusQuantity":0,"DurationInDays":0,"SaleTag":0,"CurrencyType":1,"Price":100,"SalePrice":100,
         "SaleStartTime":0,"SaleEndTime":0,"JobRequirement":-1,"RestockUnavailable":false,"RequireMinLevel":0,
         "RequireMaxLevel":0,"RequireAchievementId":0,"RequireAchievementRank":0,"PcCafe":false,"Giftable":false,
         "ShowSaleTime":false,"PromoName":"","PromoStartTime":0,"PromoEndTime":0}
        """;
        MeretMarketItemMetadata metadata = JsonSerializer.Deserialize<MeretMarketItemMetadata>(json)!;
        var item = new PremiumMarketItem(metadata, TestGameSession.Metadata(RandomItemId));
        Assert.That(item.ProductType, Is.EqualTo((byte) 1));
    }

    private static int HeldPickCount() {
        var dict = (Dictionary<(long AccountId, int ProductId), RandomSalePick>) typeof(CashTestCatalog)
            .GetField("randomSalePicks", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        return dict.Count;
    }

    // Expired picks are removed when read and swept on create once >= 1024 entries exist, and a UTC DateTime passed
    // to IsRandomSaleExpired is normalized to local time before comparing calendar days.
    [Test]
    public void ExpiredPicks_ArePrunedAndUtcNowIsNormalized() {
        var late = new DateTime(2026, 12, 8, 23, 59, 50, DateTimeKind.Local);
        var nextMorning = new DateTime(2026, 12, 9, 0, 0, 5, DateTimeKind.Local);

        Assert.That(CashTestCatalog.TryCreateRandomSalePick(100, RandomProductId, late, _ => 0, out RandomSalePick pick), Is.True);
        Assert.That(HeldPickCount(), Is.EqualTo(1));

        // Same local day passed as UTC must not falsely expire when UTC date differs from local date.
        DateTime sameDayLocal = late.AddSeconds(5); // 23:59:55 local
        Assert.That(CashTestCatalog.IsRandomSaleExpired(pick, sameDayLocal.ToUniversalTime()), Is.False);

        // Next local day: GetRandomSalePick returns null and prunes the stale entry.
        Assert.That(CashTestCatalog.GetRandomSalePick(100, RandomProductId, nextMorning), Is.Null);
        Assert.That(HeldPickCount(), Is.Zero);

        // Accumulation past 1024 expired entries triggers sweep on next create.
        for (int i = 0; i < 1024; i++) {
            Assert.That(CashTestCatalog.TryCreateRandomSalePick(10_000 + i, RandomProductId, late, _ => 0, out _), Is.True);
        }
        Assert.That(HeldPickCount(), Is.EqualTo(1024));
        Assert.That(CashTestCatalog.TryCreateRandomSalePick(99_999, RandomProductId, nextMorning, _ => 0, out _), Is.True);
        Assert.That(HeldPickCount(), Is.EqualTo(1));
    }

    // Two sessions racing for the last 1 piece of test random-sale stock: exactly one succeeds (0x1E) and pays,
    // and the other is refused as sold out (0x9F) without taking merets or giving an item.
    [KmsClientOnly] // The global Meret Market has no random sale.
    [Test]
    public void On_ConcurrentBuyForLastStock_ExactlyOneSucceeds() {
        Target.CashTestCatalog = true;
        Assert.That(CashTestCatalog.TryReserveRandomSale(CashTestCatalog.RandomSaleLimitTotal - 1), Is.True);
        Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.EqualTo(1));

        var secondTest = new TestGameSession();
        secondTest.Register(TestGameSession.Metadata(RandomItemId, slotMax: 10));
        secondTest.Start();
        secondTest.EnterMap(TestGameSession.Map(Town));
        object secondServer = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(secondTest.Session)!;
        typeof(Maple2.Server.Game.GameServer).GetField("bannerCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(secondServer, ImmutableList<SystemBanner>.Empty);
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(secondServer, new ConcurrentDictionary<int, PremiumMarketItem>());
        secondTest.Session.Currency.Meret = 50_000;
        secondTest.TakeSent();

        Assert.That(CashTestCatalog.TryCreateRandomSalePick(session.AccountId, RandomProductId, now, _ => 15, out _), Is.True);
        if (secondTest.Session.AccountId != session.AccountId) {
            Assert.That(CashTestCatalog.TryCreateRandomSalePick(secondTest.Session.AccountId, RandomProductId, now, _ => 15, out _), Is.True);
        }

        ByteReader BuildBuyPacket() => TestGameSession.Packet(writer => {
            writer.WriteByte(30);
            writer.WriteByte(0);
            writer.WriteInt(RandomProductId);
            writer.WriteLong(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteLong(0);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteLong(5925); // 7900 less 25%
            writer.WriteBool(false);
            writer.WriteByte(3);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
        });

        using var barrier = new Barrier(2);
        (byte Sub, int Code) RunBuy(TestGameSession t) {
            var h = new MeretMarketHandler {
                TableMetadata = t.TableMetadata,
                ServerTableMetadata = t.ServerTableMetadata,
                BanWordStorage = null!,
                Clock = () => now,
                RandomPicker = picker,
            };
            ByteReader reader = BuildBuyPacket();
            barrier.SignalAndWait();
            h.Handle(t.Session, reader);
            byte[] answer = t.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.MeretMarket);
            return (answer[2], answer[2] == 0x1F ? BitConverter.ToInt32(answer, answer.Length - 4) : 0);
        }

        Task<(byte Sub, int Code)> t1 = Task.Run(() => RunBuy(test));
        Task<(byte Sub, int Code)> t2 = Task.Run(() => RunBuy(secondTest));
        Task.WaitAll(t1, t2);

        (byte Sub, int Code)[] results = [t1.Result, t2.Result];
        long expectedPrice = 7900L * (100 - 25) / 100;
        long[] merets = [session.Currency.Meret, secondTest.Session.Currency.Meret];
        long[] owned = [Owned(), secondTest.Session.Item.Inventory.Find(RandomItemId).Sum(i => i.Amount)];
        Assert.Multiple(() => {
            Assert.That(results.Count(r => r == ((byte) 0x1E, 0)), Is.EqualTo(1));
            Assert.That(results.Count(r => r == ((byte) 0x1F, MeretMarketHandler.PurchaseErrorSoldOut)), Is.EqualTo(1));
            Assert.That(merets, Is.EquivalentTo(new[] { 50_000L - expectedPrice, 50_000L }));
            Assert.That(owned, Is.EquivalentTo(new[] { 1L, 0L }));
            Assert.That(CashTestCatalog.RandomSaleRemaining(), Is.Zero);
        });
    }

    // Type-1 WriteMarketItem byte-identity: writes ProductType = 1, omits the type 7/8 random-sale tail, and writes
    // BuyCount followed by the AdditionalQuantities count and child product.
    [Test]
    public void Type1WriteMarketItem_WritesProductTypeOneAndAdditionalQuantitiesWithNoRandomTail() {
        ItemMetadata itemMeta = TestGameSession.Metadata(RandomItemId);
        MeretMarketItemMetadata parentMeta = new(
            10001, 0, HomeTab, string.Empty, MeretMarketBannerTag.BlueGift, RandomItemId, 1, 1, 0, 0,
            MeretMarketItemSaleTag.None, MeretMarketCurrencyType.Meret, 1000, 1000, 0, 0, (JobFilterFlag) ~0,
            false, 0, 0, 0, 0, false, false, false, string.Empty, 0, 0);
        MeretMarketItemMetadata childMeta = parentMeta with { Id = 10002, ParentId = 10001, Quantity = 5, Price = 4500, SalePrice = 4500 };
        var parent = new PremiumMarketItem(parentMeta, itemMeta);
        parent.AdditionalQuantities.Add(new PremiumMarketItem(childMeta, itemMeta));

        var writer = new ByteWriter();
        writer.WriteMarketItem(parent);
        var r = new ByteReader(writer.ToArray(), 0);

        Assert.That(r.ReadBool(), Is.False); // kind 0 (premium)
        Assert.That(r.ReadInt(), Is.EqualTo(10001));
        Assert.That(r.ReadLong(), Is.Zero);
        Assert.That(r.ReadInt(), Is.EqualTo(10001));
        r.ReadByte();
        r.ReadUnicodeString();
        Assert.That(r.ReadByte(), Is.EqualTo(1)); // ProductType = 1
        Assert.That(r.ReadInt(), Is.Zero);        // parentId
        SkipPremiumRemainderAfterParentId(r);
        Assert.That(r.ReadBool(), Is.True); // promoData present
        r.ReadString();
        r.ReadLong();
        r.ReadLong();
        r.ReadByte();
        if (!ClientVersion.IsGms2) r.ReadUnicodeString();
        Assert.That(r.ReadBool(), Is.False); // showSaleTime
        // No 20-byte random-sale tail for type 1: next field is immediately BuyCount then sub-product count.
        Assert.That(r.ReadInt(), Is.Zero);  // buy count
        Assert.That(r.ReadByte(), Is.EqualTo(1)); // AdditionalQuantities count
        Assert.That(r.ReadBool(), Is.True); // child exists
        Assert.That(r.ReadInt(), Is.EqualTo(10002));
        r.ReadByte();
        r.ReadUnicodeString();
        Assert.That(r.ReadByte(), Is.EqualTo(1)); // child ProductType = 1
        Assert.That(r.ReadInt(), Is.EqualTo(10001)); // child parentId
        SkipPremiumRemainderAfterParentId(r);
        Assert.That(r.ReadBool(), Is.False); // child no event
        r.ReadByte();
        if (!ClientVersion.IsGms2) r.ReadUnicodeString();
        Assert.That(r.ReadBool(), Is.False); // child showSaleTime
        Assert.That(r.Available, Is.Zero);
    }

    private static void SkipPremiumRemainderAfterParentId(ByteReader r) {
        r.ReadInt();
        r.ReadInt();
        r.ReadByte();
        r.ReadByte();
        r.ReadByte();
        r.ReadLong();
        r.ReadLong();
        r.ReadBool();
        r.ReadLong();
        r.ReadLong();
        r.ReadInt();
        r.ReadInt();
        r.ReadByte();
        r.ReadInt();
        r.ReadByte();
        r.ReadShort();
        r.ReadShort();
        r.ReadInt();
        r.ReadInt();
        r.ReadByte();
        r.ReadInt();
        r.ReadInt();
        r.ReadInt();
        r.ReadInt();
        r.ReadInt();
        r.ReadByte();
        r.ReadInt();
        r.ReadString();
        r.ReadString();
        r.ReadByte();
        r.ReadByte();
        r.ReadInt();
        r.ReadByte();
        r.ReadInt();
        r.ReadInt();
        r.ReadInt();
        r.ReadBool();
        r.ReadByte();
        r.ReadInt();
    }
}
