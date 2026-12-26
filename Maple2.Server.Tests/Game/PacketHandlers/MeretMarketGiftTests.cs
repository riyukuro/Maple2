using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// MeretMarket 30 with the gift flag: a design or premium product bought for another player goes to the receiver's mailbox, paid in
// its currency by the buyer, and a refused gift answers 0x1F with the client's own error code. The ids are made up.
public class MeretMarketGiftTests {
    private const int Design = 11300001;
    private const int Product = 3000147;
    private const int Pack = 3000148;
    private const int Potion = 20300001;
    private const int Town = 90000100;
    private const byte PayMeret = 3;
    private const byte PayMeso = 1;
    private const byte PayRedMeret = 9;

    private TestGameSession buyerTest = null!;
    private TestGameSession receiverTest = null!;
    private TestGameSession sellerTest = null!;
    private GameSession buyer => buyerTest.Session;
    private string receiverName = null!;

    [SetUp]
    public void SetUp() {
        // One in-memory store, with the buyer's save fault hook (FailSave).
        buyerTest = new TestGameSession();
        receiverTest = new TestGameSession(buyerTest.Options);
        sellerTest = new TestGameSession(buyerTest.Options);
        receiverName = receiverTest.StoredCharacter().Name;

        buyerTest.SetTable(new UgcDesignTable(new Dictionary<int, UgcDesignTable.Entry> {
            [Design] = new(1, MeretMarketCurrencyType.Meret, 390, 0, 0, true),
        }));
        buyerTest.Register(TestGameSession.Metadata(Design, EquipSlot.CP, slotMax: 1), TestGameSession.Metadata(Potion, slotMax: 1000));
        buyerTest.Start();
        buyerTest.EnterMap(TestGameSession.Map(Town));
        buyer.Currency.Meret = 5000;
        buyerTest.TakeSent();
    }

    private long List(long sellerAccountId, long price = 3000) {
        buyer.ItemMetadata.TryGet(Design, out ItemMetadata? metadata);
        using GameStorage.Request db = buyerTest.Storage.Context();
        return db.CreateUgcMarketItem(new UgcMarketItem(metadata!) {
            Price = price,
            TabId = 1,
            Status = UgcMarketListingStatus.Active,
            ListingEndTime = DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds(),
            PromotionEndTime = 0,
            SellerAccountId = sellerAccountId,
            SellerCharacterId = sellerTest.CharacterId,
            SellerCharacterName = "Seller",
            Description = string.Empty,
            Tags = [],
            Look = new UgcItemLook { Name = "Design", Url = "item/ugc/design.png" },
            Blueprint = new ItemBlueprint(),
        })!.Id;
    }

    // BuyPacket::Write: kind, the product key, flag, child id, a long, index, count, shop id, the gift fields, the
    // price, a flag and the pay type, then four ints.
    private void Buy(long ugcId, string receiver, byte payType, int premiumId = 0, string message = "for you", long shownPrice = 3000, int childId = 0) {
        new MeretMarketHandler { TableMetadata = buyerTest.TableMetadata, ServerTableMetadata = buyerTest.ServerTableMetadata, BanWordStorage = null! }
            .Handle(buyer, TestGameSession.Packet(writer => {
                writer.WriteByte(30);
                writer.WriteByte(1);
                writer.WriteInt(premiumId);
                writer.WriteLong(ugcId);
                writer.WriteInt(0);
                writer.WriteInt(childId);
                writer.WriteLong(0);
                writer.WriteInt(4);
                writer.WriteInt(1);
                writer.WriteInt(0);
                writer.WriteBool(true);
                writer.WriteUnicodeString(receiver);
                writer.WriteUnicodeString(message);
                writer.WriteLong(shownPrice);
                writer.WriteBool(false);
                writer.WriteByte(payType);
                writer.WriteInt(0);
                writer.WriteInt(0);
                writer.WriteInt(0);
                writer.WriteInt(0);
            }));
    }

    private byte[] Answer() {
        List<byte[]> sent = buyerTest.TakeSent().Where(p => TestGameSession.Op(p) == SendOp.MeretMarket).ToList();
        Assert.That(sent, Has.Count.EqualTo(1));
        return sent[0];
    }

    private ICollection<Mail> ReceiverMail() {
        using GameStorage.Request db = buyerTest.Storage.Context();
        return db.GetAllMail(receiverTest.CharacterId);
    }

    private void AssertRefused(int code) {
        byte[] answer = Answer();
        Assert.Multiple(() => {
            Assert.That(answer[2], Is.EqualTo(0x1F));
            Assert.That(BitConverter.ToInt32(answer, answer.Length - 4), Is.EqualTo(code));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(5000));
            Assert.That(ReceiverMail(), Is.Empty);
            Assert.That(buyerTest.World.MailNotifications, Is.Empty);
        });
    }

    // The World is told of the gift and not waited for: one that hangs held the buyer's answer.
    [Test]
    public void AGift_DoesNotWaitForAHungWorld() {
        long id = List(sellerTest.AccountId);

        bool ended = buyerTest.World.EndsWhileMailNoticesHang(() => Buy(id, receiverName, PayMeret));

        Assert.Multiple(() => {
            Assert.That(ended, Is.True, "the purchase waited for the World's answer to the notice");
            Assert.That(Answer()[2], Is.EqualTo(0x1E));
            Assert.That(buyerTest.World.MailNotifications.Select(notice => (notice.CharacterId, notice.MailId, notice.Gift.ItemId)),
                Is.EqualTo(new[] { (receiverTest.CharacterId, ReceiverMail().Single().Id, Design) }));
        });
    }

    [Test]
    public void AGift_GoesToTheReceiversMailbox_PaidInMerets() {
        long id = List(sellerTest.AccountId);

        Buy(id, receiverName, PayMeret);

        byte[] answer = Answer();
        Mail mail = ReceiverMail().Single();
        Assert.Multiple(() => {
            Assert.That(buyerTest.Errors, Is.Empty);
            Assert.That(answer[2], Is.EqualTo(0x1E));
            // The echoed record: the gift byte after the 41 bytes of kind, key, flag, ids, index, count and shop id.
            Assert.That(answer[3 + 41], Is.EqualTo(1));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(5000 - 3000));
            Assert.That(mail.Type, Is.EqualTo(MailType.System));
            Assert.That(mail.Items.Single().Id, Is.EqualTo(Design));
            Assert.That(mail.Items.Single().Template?.Name, Is.EqualTo("Design"));
            Assert.That(mail.ContentArgs, Is.EqualTo(new List<(string, string)> { ("str", buyer.PlayerName), ("str", "for you") }));
            Assert.That(buyer.Item.Inventory.Find(Design), Is.Empty);
        });
        MailNotificationRequest notice = buyerTest.World.MailNotifications.Single();
        Assert.Multiple(() => {
            Assert.That(notice.CharacterId, Is.EqualTo(receiverTest.CharacterId));
            Assert.That(notice.MailId, Is.EqualTo(mail.Id));
            Assert.That(notice.Gift.Sender, Is.EqualTo(buyer.PlayerName));
            Assert.That(notice.Gift.ItemId, Is.EqualTo(Design));
            Assert.That(notice.Gift.UgcUrl, Is.EqualTo("item/ugc/design.png"));
            Assert.That(notice.Gift.UgcTitle, Is.EqualTo("Design"));
        });
        // The sale is the seller's like any other sale.
        using GameStorage.Request db = buyerTest.Storage.Context();
        Assert.That(db.GetUgcMarketItem(id)!.SalesCount, Is.EqualTo(1));
    }

    [Test]
    public void AGiftMessage_IsEscapedInTheMailArgs() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeret, message: "a \"<b>\" & c");

        Assert.That(ReceiverMail().Single().ContentArgs.Last().Value, Is.EqualTo("a &quot;&lt;b&gt;&quot; &amp; c"));
    }

    // The message is stored in the receiver's mail: one longer than a mail's content is refused before anything is
    // paid (code 1, the generic text); one of exactly that length goes through.
    [Test]
    public void AGiftMessage_LongerThanAMail_IsRefused() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeret, message: new string('a', MailRules.MaxContentLength + 1));
        AssertRefused(1);

        Buy(List(sellerTest.AccountId), receiverName, PayMeret, message: new string('a', MailRules.MaxContentLength));
        Assert.That(ReceiverMail(), Has.Count.EqualTo(1));
    }

    // A premium product no market has.
    [KmsClientOnly]
    [Test]
    public void AnUnknownPremiumProductGift_IsRefused() {
        SetMarket();
        Buy(0, receiverName, PayMeret, premiumId: 5);
        AssertRefused(0xA4);
    }

    #region Premium products
    private static MeretMarketItemMetadata Row(int id, int parentId = 0, int quantity = 1, long price = 3000, MeretMarketCurrencyType currency = MeretMarketCurrencyType.Meret) {
        return new MeretMarketItemMetadata(id, parentId, 1, string.Empty, MeretMarketBannerTag.None, Potion, 1, quantity, 0, 0,
            MeretMarketItemSaleTag.None, currency, price, price, 0, 0, (JobFilterFlag) ~0, false, 0, 0, 0, 0, false, false,
            false, string.Empty, 0, 0) { Giftable = true };
    }

    private void SetMarket(params MeretMarketItemMetadata[] rows) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(buyer)!;
        var table = new MeretMarketTable(rows.ToDictionary(row => row.Id));
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(table, id => buyer.ItemMetadata.TryGet(id, out ItemMetadata? item) ? item : null));
    }

    // CMeratMarketPremiumProduct::IsGiftable: a product of type 1 with the gift flag and no buy limit. It was refused
    // like a product that cannot be given.
    [Test]
    public void APremiumGift_GoesToTheReceiversMailbox() {
        SetMarket(Row(Product));

        Buy(0, receiverName, PayMeret, premiumId: Product);

        byte[] answer = Answer();
        Assert.That(answer[2], Is.EqualTo(0x1E));
        Mail mail = ReceiverMail().Single();
        MailNotificationRequest notice = buyerTest.World.MailNotifications.Single();
        Assert.Multiple(() => {
            Assert.That(Echo(answer), Is.EqualTo((true, receiverName, "for you", 3000L, PayMeret)));
            Assert.That((mail.Items.Single().Id, mail.Items.Single().Amount), Is.EqualTo((Potion, 1)));
            Assert.That(mail.ContentArgs, Is.EqualTo(new List<(string, string)> { ("str", buyer.PlayerName), ("str", "for you") }));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(2000));
            Assert.That(StoredMeret(), Is.EqualTo(2000));
            Assert.That(buyer.Item.Inventory.Find(Potion), Is.Empty);
            Assert.That((notice.CharacterId, notice.MailId, notice.Gift.ItemId, notice.Gift.Amount), Is.EqualTo((receiverTest.CharacterId, mail.Id, Potion, 1)));
        });
    }

    // The picked option of the bill: the pack's own price and amount.
    [Test]
    public void APackGift_GivesThePack() {
        SetMarket(Row(Product), Row(Pack, parentId: Product, quantity: 10, price: 4500));

        Buy(0, receiverName, PayMeret, premiumId: Product, childId: Pack, shownPrice: 4500);

        Assert.That(Answer()[2], Is.EqualTo(0x1E));
        Assert.Multiple(() => {
            Assert.That((ReceiverMail().Single().Items.Single().Id, ReceiverMail().Single().Items.Single().Amount), Is.EqualTo((Potion, 10)));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(500));
        });
    }

    // The pay type is the product's currency, and that wallet pays.
    [Test]
    public void APremiumGiftInRedMerets_IsPaidInRedMerets() {
        buyer.Currency.GameMeret = 4000;
        SetMarket(Row(Product, currency: MeretMarketCurrencyType.RedMeret));

        Buy(0, receiverName, PayMeret, premiumId: Product);
        AssertRefused(0x87);
        Buy(0, receiverName, PayRedMeret, premiumId: Product);

        Assert.That(Answer()[2], Is.EqualTo(0x1E));
        Assert.Multiple(() => {
            Assert.That(buyer.Currency.GameMeret, Is.EqualTo(1000));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(5000));
            Assert.That(ReceiverMail(), Has.Count.EqualTo(1));
        });
    }

    private static IEnumerable<TestCaseData> NotGiftable() {
        yield return new TestCaseData(Row(Product) with { Giftable = false }).SetName("APremiumGift_WithoutTheFlag_IsRefused");
        yield return new TestCaseData(Row(Product) with { BuyLimitType = CashBuyLimitType.Account, BuyLimitMax = 5 }).SetName("APremiumGift_WithABuyLimit_IsRefused");
        yield return new TestCaseData(Row(Product) with { ProductType = 8 }).SetName("APremiumGift_OfARandomSale_IsRefused");
    }

    [KmsClientOnly]
    [TestCaseSource(nameof(NotGiftable))]
    public void APremiumGift_NotGiftable(MeretMarketItemMetadata row) {
        SetMarket(row);
        Buy(0, receiverName, PayMeret, premiumId: Product);
        AssertRefused(0xA4);
    }

    // The client's gift switches: the bill offers a premium gift with Gift and GiftPremium on, a design's with Gift and
    // GiftUgc (FUN_1406a5840 and FUN_1406a5800, commonfiles/meratmarketbasketinfo.cpp). They are off in the NA data.
    [KmsClientOnly]
    [TestCase("Gift", true, true)]
    [TestCase("GiftPremium", true, false)]
    [TestCase("GiftUgc", false, true)]
    public void AGiftWithItsFeatureOff_IsRefused(string feature, bool premiumRefused, bool designRefused) {
        SetMarket(Row(Product, price: 1000));
        long design = List(sellerTest.AccountId);
        buyerTest.SetFeaturesOff(feature);

        Buy(0, receiverName, PayMeret, premiumId: Product, shownPrice: 1000);
        byte[] premium = Answer();
        Buy(design, receiverName, PayMeret);
        byte[] ugc = Answer();

        Assert.Multiple(() => {
            Assert.That(premium[2], Is.EqualTo(premiumRefused ? 0x1F : 0x1E));
            Assert.That(ugc[2], Is.EqualTo(designRefused ? 0x1F : 0x1E));
            Assert.That(BitConverter.ToInt32((premiumRefused ? premium : ugc)[^4..]), Is.EqualTo(0xA4));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(5000 - (premiumRefused ? 0 : 1000) - (designRefused ? 0 : 3000)));
        });
    }

    // A limited set is never a gift, whatever its flag.
    [KmsClientOnly]
    [Test]
    public void ASetGift_IsRefused() {
        SetMarket(Row(Product) with { ProductType = 3 }, Row(Pack, parentId: Product));
        Buy(0, receiverName, PayMeret, premiumId: Product);
        AssertRefused(0xA4);
        Buy(0, receiverName, PayMeret, premiumId: Product, childId: Pack);
        AssertRefused(0xA4);
    }

    // The checks of a buy and of a gift hold for a premium gift as well.
    [KmsClientOnly]
    [Test]
    public void APremiumGift_IsCheckedAsABuyAndAsAGift() {
        SetMarket(Row(Product));
        Buy(0, receiverName, PayMeret, premiumId: Product, shownPrice: 1);
        AssertRefused(0x95);
        Buy(0, "nobody-here", PayMeret, premiumId: Product);
        AssertRefused(0xA6);

        SetMarket(Row(Product) with { SaleEndTime = 1 });
        Buy(0, receiverName, PayMeret, premiumId: Product);
        AssertRefused(0xAC);

        SetMarket(Row(Product, price: 6000));
        Buy(0, receiverName, PayMeret, premiumId: Product, shownPrice: 6000);
        AssertRefused(0x88);
    }

    // The price is back before the account lock is: a save that waits for the lock stored the wallet without it.
    [Test]
    public void AGiftThatIsNotStored_GivesThePriceBackBeforeTheLock() {
        SetMarket(Row(Product));
        long? atRelease = null;
        buyerTest.World.OnRelease = () => atRelease = buyer.Currency.Meret;
        buyerTest.FailSave = WalletSave;

        Buy(0, receiverName, PayMeret, premiumId: Product);
        buyerTest.FailSave = null;

        AssertRefused(1);
        Assert.That(atRelease, Is.EqualTo(5000));
    }

    [Test]
    public void APremiumGiftWhoseWalletIsNotStored_GivesNothing() {
        SetMarket(Row(Product));
        buyerTest.FailSave = WalletSave;

        Buy(0, receiverName, PayMeret, premiumId: Product);
        buyerTest.FailSave = null;

        AssertRefused(1);
        Assert.That(StoredMeret(), Is.Not.EqualTo(2000));
    }
    #endregion

    // A design's currency is merets: a gift paid any other way is s_meratmarket_error_buy_invalid_price_type.
    [Test]
    public void AGiftPaidInMesos_IsRefused() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeso);
        AssertRefused(0x87);
    }

    // The listing's price is not the one the gift page shows: 0x95, nothing paid or mailed.
    [KmsClientOnly]
    [Test]
    public void AGiftAtAnotherPrice_IsRefused() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeret, shownPrice: 2999);
        AssertRefused(0x95);
    }

    [KmsClientOnly]
    [Test]
    public void AGiftToNoOne_IsRefused() {
        Buy(List(sellerTest.AccountId), "nobody-here", PayMeret);
        AssertRefused(0xA6);
    }

    // A character whose deletion has begun takes no gift.
    [KmsClientOnly]
    [Test]
    public void AGiftToACharacterBeingDeleted_IsRefused() {
        using (GameStorage.Request db = buyerTest.Storage.Context()) {
            Assert.That(db.UpdateDelete(receiverTest.AccountId, receiverTest.CharacterId, DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds()), Is.True);
        }

        Buy(List(sellerTest.AccountId), receiverName, PayMeret);
        AssertRefused(0xA6);
    }

    // The echoed record after the 41 bytes: the gift flag, the receiver, the message, the price, a byte and the pay type.
    private static (bool Gift, string Receiver, string Message, long Price, byte PayType) Echo(byte[] answer) {
        var reader = new ByteReader(answer, 3 + 41);
        bool gift = reader.ReadBool();
        string receiver = reader.ReadUnicodeString();
        string message = reader.ReadUnicodeString();
        long price = reader.ReadLong();
        reader.ReadByte();
        return (gift, receiver, message, price, reader.ReadByte());
    }

    [Test]
    public void AGift_EchoesTheReceiverAndPayType() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeret);

        byte[] answer = Answer();
        Assert.That(answer[2], Is.EqualTo(0x1E));
        Assert.That(Echo(answer), Is.EqualTo((true, receiverName, "for you", 3000L, PayMeret)));
    }

    [Test]
    public void ARefusedGift_EchoesTheReceiverAndPayType() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeso);

        byte[] answer = Answer();
        Assert.That(answer[2], Is.EqualTo(0x1F));
        Assert.That(Echo(answer), Is.EqualTo((true, receiverName, "for you", 3000L, PayMeso)));
    }

    [KmsClientOnly]
    [Test]
    public void AGiftToTheBuyersOwnAccount_IsRefused() {
        using (GameStorage.Request db = buyerTest.Storage.Context()) {
            db.CreateCharacter(new Character {
                AccountId = buyerTest.AccountId,
                Name = "SecondOfBuyer",
                Gender = Gender.Female,
                Job = Job.Newbie,
                Mastery = new Mastery(),
                MapId = 2000023,
                ReturnMaps = new LimitedStack<int>(3, 2000023),
            });
        }

        Buy(List(sellerTest.AccountId), "SecondOfBuyer", PayMeret);
        AssertRefused(0xB3);
    }

    [KmsClientOnly]
    [Test]
    public void AGiftOfTheBuyersOwnDesign_IsRefused() {
        Buy(List(buyerTest.AccountId), receiverName, PayMeret);
        AssertRefused(0x91);
    }

    [Test]
    public void AGiftWithoutEnoughMerets_IsRefused() {
        buyer.Currency.Meret = 100;
        Buy(List(sellerTest.AccountId), receiverName, PayMeret);

        byte[] answer = Answer();
        Assert.That(BitConverter.ToInt32(answer, answer.Length - 4), Is.EqualTo(0x88));
        Assert.That(buyer.Currency.Meret, Is.EqualTo(100));
        Assert.That(ReceiverMail(), Is.Empty);
    }

    #region Stored with the wallet
    // The save of the wallet: SaveCurrency writes the account's and the character's currency columns.
    private static bool WalletSave(DbContext context) =>
        context.ChangeTracker.Entries().Any(entry => entry.State == EntityState.Modified && entry.Entity is Maple2.Database.Model.Account or Maple2.Database.Model.Character);

    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(buyerTest.Options);
        return context.Account.AsNoTracking().Single(row => row.Id == buyerTest.AccountId).Currency.Meret;
    }

    // The gift mail, the sale and the buyer's wallet are stored in one transaction: the stored wallet holds the take
    // at once. Before, the mail and the sale were stored and the wallet was left to a later save, so a crash in
    // between delivered the gift and gave the merets back.
    [Test]
    public void AGift_StoresTheBuyersWalletWithTheMail() {
        Buy(List(sellerTest.AccountId), receiverName, PayMeret);

        Assert.Multiple(() => {
            Assert.That(Answer()[2], Is.Not.EqualTo(0x1F));
            Assert.That(ReceiverMail(), Has.Count.EqualTo(1));
            Assert.That(buyer.Currency.Meret, Is.EqualTo(2000));
            Assert.That(StoredMeret(), Is.EqualTo(2000));
        });
    }

    // The wallet cannot be stored: no mail, no sale, the merets back, and the generic error.
    [Test]
    public void AGiftWhoseWalletIsNotStored_GivesNothing() {
        long listing = List(sellerTest.AccountId);
        buyerTest.FailSave = WalletSave;

        Buy(listing, receiverName, PayMeret);
        buyerTest.FailSave = null;

        AssertRefused(1);
        using GameStorage.Request db = buyerTest.Storage.Context();
        Assert.That(db.GetMySoldUgcListings(sellerTest.AccountId), Is.Empty);
    }
    #endregion

    // Mail 0x16 as ReadGiftNew reads it.
    [Test]
    public void MailGift_Layout() {
        byte[] bytes = MailPacket.Gift("Ab", 11300001, 4, 1, "u", "T").ToArray();

        var expected = new ByteWriter();
        expected.WriteShort((short) SendOp.Mail);
        expected.WriteByte(0x16);
        expected.WriteUnicodeString("Ab");
        expected.WriteByte(0);
        expected.WriteInt(11300001);
        expected.WriteByte(4);
        expected.WriteInt(1);
        expected.WriteString("u");
        expected.WriteUnicodeString("T");
        Assert.That(bytes, Is.EqualTo(expected.ToArray()));
    }
}
