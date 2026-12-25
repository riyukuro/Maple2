using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Database.Model;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The buy limit of a premium product: how many an account or a character may buy in a day, a week, a month or ever.
// The client reads the limit and the count with the product (CMeratMarketPremiumProduct::Read) and takes the new count
// from the buy's answer; a buy over the limit is refused with 0x9D before anything is paid.
public class MeretMarketLimitTests {
    private const int ItemId = 20000001;
    private const int Town = 90000100;
    private const int Product = 3000147;
    private const int BigPack = 3000900;
    private const int Other = 3000148;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private DateTimeOffset now;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(ItemId, slotMax: 1000));
        test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meret = 5000;
        now = new DateTimeOffset(DateTime.Now.Date.AddHours(12));
        test.TakeSent();
    }

    private static MeretMarketItemMetadata Row(int id, int parentId = 0, int quantity = 1) {
        return new MeretMarketItemMetadata(id, parentId, 1, string.Empty, MeretMarketBannerTag.None, ItemId, 1, quantity, 0, 0,
            MeretMarketItemSaleTag.None, MeretMarketCurrencyType.Meret, 100, 0, 0, 0, (JobFilterFlag) ~0, false, 0, 0, 0, 0, false, false,
            false, string.Empty, 0, 0);
    }

    private static MeretMarketItemMetadata Limited(int max, CashBuyLimitType type = CashBuyLimitType.Account, ResetType reset = ResetType.Default) =>
        Row(Product) with { BuyLimitType = type, BuyLimitMax = max, BuyLimitReset = reset };

    private void SetMarket(params MeretMarketItemMetadata[] rows) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var table = new MeretMarketTable(rows.ToDictionary(row => row.Id));
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(table, id => session.ItemMetadata.TryGet(id, out ItemMetadata? item) ? item : null));
    }

    private MeretMarketHandler Handler() => new() {
        TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = null!, Clock = () => now.DateTime,
    };

    // Buys and returns the answer's command, the refusal's code, and the counts of a taken buy (its first two of four ints).
    private (byte Sub, int Code, int Bought, int Sold) Buy(int premiumId, int childId = 0) {
        test.TakeSent();
        Handler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(30);
            writer.WriteByte(0);
            writer.WriteInt(premiumId);
            writer.WriteLong(0);
            writer.WriteInt(0);
            writer.WriteInt(childId);
            writer.WriteLong(0);
            writer.WriteInt(0);
            writer.WriteInt(1);
            writer.WriteInt(0);
            writer.WriteBool(false);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteUnicodeString(string.Empty);
            writer.WriteLong(100);
            writer.WriteBool(false);
            writer.WriteByte(3);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
            writer.WriteInt(0);
        }));
        byte[] answer = test.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.MeretMarket);
        return answer[2] == 0x1F
            ? (answer[2], BitConverter.ToInt32(answer, answer.Length - 4), 0, 0)
            : (answer[2], 0, BitConverter.ToInt32(answer, answer.Length - 16), BitConverter.ToInt32(answer, answer.Length - 12));
    }

    private long Owned() => session.Item.Inventory.Find(ItemId).Sum(item => item.Amount);

    private static readonly (byte, int, int, int) LimitReached = (0x1F, 0x9D, 0, 0);

    [TestCase(CashBuyLimitType.Account)]
    [TestCase(CashBuyLimitType.Character)]
    public void ABuyOverTheLimit_IsRefusedAndPaysNothing(CashBuyLimitType type) {
        SetMarket(Limited(2, type));

        Assert.That(Buy(Product), Is.EqualTo(((byte) 0x1E, 0, 1, 0)));
        Assert.That(Buy(Product), Is.EqualTo(((byte) 0x1E, 0, 2, 0)));
        Assert.That(Buy(Product), Is.EqualTo(LimitReached));

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(4800));
            Assert.That(Owned(), Is.EqualTo(2));
        });
    }

    // A product without a limit (every row of a table made before the limits) is sold as before, and nothing is counted.
    [Test]
    public void AProductWithoutALimit_CountsNothing() {
        SetMarket(Row(Product), Limited(1) with { Id = Other });

        Buy(Product);
        Buy(Product);
        Assert.That(Buy(Product), Is.EqualTo(((byte) 0x1E, 0, 0, 0)));
        Assert.That(Buy(Other), Is.EqualTo(((byte) 0x1E, 0, 1, 0)));

        using var context = new Ms2Context(test.Options);
        Assert.That(context.MeretMarketBuyCount.AsNoTracking().Select(row => row.MarketId).ToList(), Is.EqualTo(new[] { Other }));
    }

    // The limit is the product's: a buy of its bigger pack counts for it, and is refused with it.
    [Test]
    public void ABiggerPack_CountsForItsProduct() {
        SetMarket(Limited(2), Row(BigPack, Product, quantity: 10));

        Assert.That(Buy(Product, BigPack), Is.EqualTo(((byte) 0x1E, 0, 1, 0)));
        Assert.That(Buy(Product), Is.EqualTo(((byte) 0x1E, 0, 2, 0)));
        Assert.That(Buy(Product, BigPack), Is.EqualTo(LimitReached));
        Assert.That(Owned(), Is.EqualTo(11));
    }

    // Another character of the account has the account's count, but its own character count.
    [TestCase(CashBuyLimitType.Account, true)]
    [TestCase(CashBuyLimitType.Character, false)]
    public void AnotherCharactersBuy_CountsForTheAccountOnly(CashBuyLimitType type, bool refused) {
        SetMarket(Limited(1, type));
        using (var context = new Ms2Context(test.Options)) {
            context.MeretMarketBuyCount.Add(new MeretMarketBuyCount {
                Owner = type,
                OwnerId = type == CashBuyLimitType.Account ? test.AccountId : test.CharacterId + 1,
                MarketId = Product,
                Count = 1,
                LastBuy = now.ToUnixTimeSeconds(),
            });
            context.SaveChanges();
        }

        Assert.That(Buy(Product), Is.EqualTo(refused ? LimitReached : ((byte) 0x1E, 0, 1, 0)));
    }

    [TestCase(ResetType.Default, 400, true)]
    [TestCase(ResetType.Day, 0, true)]
    [TestCase(ResetType.Day, 1, false)]
    [TestCase(ResetType.Week, 7, false)]
    [TestCase(ResetType.Month, 31, false)]
    public void TheReset_StartsTheCountAgain(ResetType reset, int daysLater, bool refused) {
        SetMarket(Limited(1, reset: reset));
        Assert.That(Buy(Product).Sub, Is.EqualTo(0x1E));

        now = now.AddDays(daysLater);

        Assert.That(Buy(Product), Is.EqualTo(refused ? LimitReached : ((byte) 0x1E, 0, 1, 0)));
        if (!refused) {
            Assert.That(Buy(Product), Is.EqualTo(LimitReached), "the new window has its own limit");
        }
    }

    // The last one was taken by another buy after this one's checks: the purchase save compares again.
    [Test]
    public void TheLastOneTakenMeanwhile_IsRefusedInTheStore() {
        SetMarket(Limited(1));
        using GameStorage.Request db = test.Storage.Context();
        MeretMarketTake take = MeretMarketLimits.Takes(Limited(1), test.AccountId, test.CharacterId, now).Single();

        Assert.That(db.TakeMeretMarketBuys([take], now.ToUnixTimeSeconds(), out MeretMarketTake? full), Is.True);
        Assert.That(full, Is.Null);
        Assert.That(db.TakeMeretMarketBuys([take], now.ToUnixTimeSeconds(), out full), Is.False);
        Assert.That(full, Is.EqualTo(take));
    }

    // A buy that is not stored pays nothing, and the product can still be bought.
    [Test]
    public void ABuyThatIsNotStored_LeavesTheWallet() {
        SetMarket(Limited(1));
        test.FailSave = _ => true;

        Assert.That(Buy(Product).Sub, Is.EqualTo(0x1F));

        test.FailSave = null;
        Assert.That(session.Currency.Meret, Is.EqualTo(5000));
        Assert.That(Owned(), Is.Zero);
    }

    // The product's row in a list: the limit's type, number and reset, and the player's count.
    [Test]
    public void TheList_HasTheLimitAndTheCount() {
        SetMarket(Limited(5, CashBuyLimitType.Character, ResetType.Week));
        Buy(Product);
        PremiumMarketItem item = session.GetPremiumMarketItem(Product)!;

        test.TakeSent();
        Handler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(32);
            writer.WriteInt(1);
            writer.WriteInt(Product);
        }));
        byte[] sent = test.TakeSent().Single(p => TestGameSession.Op(p) == SendOp.MeretMarket);

        byte[] expected = MeretMarketPacket.PremiumById([item], null, _ => new MeretMarketCounts(1, 0)).ToArray();
        byte[] uncounted = MeretMarketPacket.PremiumById([item]).ToArray();
        Assert.Multiple(() => {
            Assert.That(Convert.ToHexString(sent), Is.EqualTo(Convert.ToHexString(expected)));
            Assert.That(Convert.ToHexString(sent), Is.Not.EqualTo(Convert.ToHexString(uncounted)));
            Assert.That(sent, Has.Length.EqualTo(uncounted.Length));
        });
    }
}
