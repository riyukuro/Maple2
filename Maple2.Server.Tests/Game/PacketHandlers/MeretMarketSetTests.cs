using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Tools.Extensions;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// A limited set (product type 3): the client's bill lists the contents at one price and sends one buy for the set, which
// gives all of them; the set has one stock for all buyers (CMeratMarketPremiumProduct::Read, ReadLimitProducts,
// IsLimitSoldOut, commonfiles/meratmarketbasketinfo.cpp; OpenBuyBill, uimeratmarketcommon.cpp).
public class MeretMarketSetTests {
    private const int ItemId = 20000001;
    private const int FirstItem = 20000002;
    private const int SecondItem = 20000003;
    private const int Town = 90000100;
    private const int Set = 3000200;
    private const int First = 3000201;
    private const int Second = 3000202;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        foreach (int id in new[] { ItemId, FirstItem, SecondItem }) {
            test.Register(TestGameSession.Metadata(id, slotMax: 10));
        }
        test.Start();
        test.EnterMap(TestGameSession.Map(Town));
        session.Currency.Meret = 5000;
        test.TakeSent();
    }

    private static MeretMarketItemMetadata Row(int id, int itemId, int parentId = 0, int quantity = 1, int bonus = 0, int days = 0) {
        return new MeretMarketItemMetadata(id, parentId, 7, string.Empty, MeretMarketBannerTag.None, itemId, 1, quantity, bonus, days,
            MeretMarketItemSaleTag.None, MeretMarketCurrencyType.Meret, 500, 400, 0, 0, (JobFilterFlag) ~0, false, 0, 0, 0, 0, false, false,
            false, string.Empty, 0, 0);
    }

    private void SetMarket(int limitCount) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var table = new MeretMarketTable(new[] {
            Row(Set, ItemId) with { ProductType = 3, LimitCount = limitCount },
            Row(First, FirstItem, Set, quantity: 2, bonus: 1),
            Row(Second, SecondItem, Set, days: 7),
        }.ToDictionary(row => row.Id));
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(table, id => session.ItemMetadata.TryGet(id, out ItemMetadata? item) ? item : null));
    }

    // The answer's command, the refusal's code, and the counts of a taken buy (its first two of four ints).
    private (byte Sub, int Code, int Bought, int Sold) Buy(int childId = 0, long price = 400) {
        test.TakeSent();
        var handler = new MeretMarketHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = null! };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(30);
            writer.WriteByte(0);
            writer.WriteInt(Set);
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
            writer.WriteLong(price);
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

    private Dictionary<int, int> Bag() => new[] { ItemId, FirstItem, SecondItem }
        .Select(id => (id, amount: session.Item.Inventory.Find(id).Sum(item => item.Amount)))
        .Where(owned => owned.amount > 0).ToDictionary(owned => owned.id, owned => owned.amount);

    private int Mails() {
        using var context = new Ms2Context(test.Options);
        return context.Mail.AsNoTracking().Count(mail => mail.ReceiverId == test.CharacterId);
    }

    // One price, all the contents (with their own bonus and duration), and not the set's own item.
    [Test]
    public void ASet_GivesItsContentsForOnePrice() {
        SetMarket(limitCount: 5);

        Assert.That(Buy(), Is.EqualTo(((byte) 0x1E, 0, 0, 1)));

        Assert.Multiple(() => {
            Assert.That(session.Currency.Meret, Is.EqualTo(4600));
            Assert.That(Bag(), Is.EqualTo(new Dictionary<int, int> { [FirstItem] = 3, [SecondItem] = 1 }));
            Assert.That(session.Item.Inventory.Find(FirstItem).Single().ExpiryTime, Is.Zero);
            Assert.That(session.Item.Inventory.Find(SecondItem).Single().ExpiryTime, Is.GreaterThan(DateTime.Now.AddDays(6).ToEpochSeconds()));
        });
    }

    [Test]
    public void ASoldOutSet_IsRefusedAndPaysNothing() {
        SetMarket(limitCount: 1);
        Assert.That(Buy().Sub, Is.EqualTo(0x1E));

        Assert.That(Buy(), Is.EqualTo(((byte) 0x1F, ClientCodes.OfMeretMarket(0x9F), 0, 0)));

        Assert.That(session.Currency.Meret, Is.EqualTo(4600));
        Assert.That(Bag()[FirstItem], Is.EqualTo(3));
    }

    // The stock is all buyers' (the last one may have gone to another account).
    [Test]
    public void AnotherAccountsBuy_TakesTheStock() {
        SetMarket(limitCount: 1);
        using (var db = test.Storage.Context()) {
            Assert.That(db.TakeMeretMarketBuys(MeretMarketLimits.Takes(session.GetPremiumMarketItem(Set)!.Metadata, test.AccountId + 1, test.CharacterId + 1,
                DateTimeOffset.Now), 1, out _), Is.True);
        }

        Assert.That(Buy(), Is.EqualTo(((byte) 0x1F, ClientCodes.OfMeretMarket(0x9F), 0, 0)));
    }

    // Without a number of sets there is no end to them.
    [Test]
    public void ASetWithoutAStock_IsNotCounted() {
        SetMarket(limitCount: 0);

        Assert.That(Buy(), Is.EqualTo(((byte) 0x1E, 0, 0, 0)));
        Assert.That(Buy(), Is.EqualTo(((byte) 0x1E, 0, 0, 0)));
    }

    // The bill never sends a content's id, and its price is the set's sale price.
    [TestCase(First, 400, 0x6A)]
    [TestCase(0, 500, 0x95)]
    public void AContentAloneOrAnOldPrice_IsRefused(int childId, long price, int code) {
        SetMarket(limitCount: 5);

        Assert.That(Buy(childId, price), Is.EqualTo(((byte) 0x1F, ClientCodes.OfMeretMarket(code), 0, 0)));

        Assert.That(session.Currency.Meret, Is.EqualTo(5000));
        Assert.That(Bag(), Is.Empty);
    }

    // One slot open for two contents: the whole set goes by mail.
    [Test]
    public void ABagThatTakesOnlyAPart_GetsTheSetByMail() {
        SetMarket(limitCount: 5);
        var tabs = (Dictionary<InventoryType, ItemCollection>) typeof(InventoryManager).GetField("tabs", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(session.Item.Inventory)!;
        tabs[session.Field!.ItemDrop.CreateItem(FirstItem)!.Inventory] = new ItemCollection(1);

        Assert.That(Buy().Sub, Is.EqualTo(0x1E));

        Assert.Multiple(() => {
            Assert.That(Bag(), Is.Empty);
            Assert.That(Mails(), Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(4600));
        });
    }

    // A set that is not stored gives nothing, costs nothing and is still there.
    [Test]
    public void ASetThatIsNotStored_LeavesTheWalletAndTheStock() {
        SetMarket(limitCount: 1);
        test.FailSave = _ => true;
        Assert.That(Buy().Sub, Is.EqualTo(0x1F));
        test.FailSave = null;

        Assert.That(session.Currency.Meret, Is.EqualTo(5000));
        Assert.That(Bag(), Is.Empty);
        Assert.That(Mails(), Is.Zero);
    }

    // After the player's count the number sold, then the contents as the sub-products of type 1.
    [Test]
    public void TheProduct_HasTheNumberSoldAndTheContents() {
        SetMarket(limitCount: 5);
        PremiumMarketItem set = session.GetPremiumMarketItem(Set)!;
        var writer = new ByteWriter();
        writer.WriteMarketItem(set, counts: _ => new MeretMarketCounts(2, 3));

        var tail = new ByteWriter();
        tail.WriteInt(2);
        tail.WriteInt(3);
        tail.WriteByte(2);
        foreach (PremiumMarketItem content in set.AdditionalQuantities) {
            tail.WriteBool(true);
            tail.WriteClass<PremiumMarketItem>(content);
            tail.WriteBool(false);
            tail.WriteByte();
            if (!ClientVersion.IsGms2) tail.WriteUnicodeString();
            tail.WriteBool(false);
        }
        Assert.That(Convert.ToHexString(writer.ToArray()), Does.EndWith(Convert.ToHexString(tail.ToArray())));
        Assert.That(set.AdditionalQuantities.Select(content => content.ItemMetadata.Id), Is.EquivalentTo(new[] { FirstItem, SecondItem }));
    }
}
