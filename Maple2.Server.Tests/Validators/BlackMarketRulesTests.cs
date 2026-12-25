using Maple2.Model.Enum;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;

namespace Maple2.Server.Tests.Validators;

public class BlackMarketRulesTests {
    // BlackMarket 0x005F mode 2: i64 item uid, i64 price, i32 count.
    [TestCase(100L, 3, 10, true)]
    [TestCase(100L, 10, 10, true)]
    [TestCase(100L, 11, 10, false)]
    [TestCase(100L, 0, 10, false)]
    [TestCase(100L, -1, 10, false)] // a negative count made the deposit negative
    [TestCase(0L, 1, 10, false)]
    [TestCase(-100L, 1, 10, false)] // a negative price paid the buyer
    [TestCase(long.MaxValue, 2, 10, false)]
    public void AddPacket(long price, int count, int owned, bool expected) {
        var writer = new ByteWriter();
        writer.WriteShort(0x005F);
        writer.WriteByte(2);
        writer.WriteLong(77);
        writer.WriteLong(price);
        writer.WriteInt(count);
        var packet = new ByteReader(writer.ToArray(), 2);
        Assert.That(packet.ReadByte(), Is.EqualTo(2));
        Assert.That(packet.ReadLong(), Is.EqualTo(77));
        long readPrice = packet.ReadLong();
        int readCount = packet.ReadInt();
        Assert.That(packet.Available, Is.EqualTo(0));
        bool ok = BlackMarketRules.IsSaleCount(readCount, owned)
                  && BlackMarketRules.IsSalePrice(readPrice, 0, 0)
                  && BlackMarketRules.IsSaleTotal(readPrice, readCount);
        Assert.That(ok, Is.EqualTo(expected));
    }

    [TestCase(50L, 100L, 1000L, false)]
    [TestCase(100L, 100L, 1000L, true)]
    [TestCase(1000L, 100L, 1000L, true)]
    [TestCase(1001L, 100L, 1000L, false)]
    public void PriceBounds(long price, long min, long max, bool expected) {
        Assert.That(BlackMarketRules.IsSalePrice(price, min, max), Is.EqualTo(expected));
    }

    // The bounds hold for the total, as the client's register button tests them.
    [TestCase(50L, 4, true)]     // 200: a herb at 50 each
    [TestCase(50L, 19, true)]
    [TestCase(50L, 1, false)]    // 50 < 100
    [TestCase(100L, 1, true)]
    [TestCase(600L, 2, false)]   // 1200 > 1000
    [TestCase(0L, 4, false)]
    [TestCase(long.MaxValue / 2, 3, false)]
    public void ListingBoundsAreForTheTotal(long price, int count, bool expected) {
        Assert.That(BlackMarketRules.IsSaleListing(price, count, 100, 1000), Is.EqualTo(expected));
    }

    [Test]
    public void LockedAndBoundItemsAreNotListed() {
        Assert.That(BlackMarketRules.CanList(false, true, TransferFlag.Trade, 0, false), Is.True);
        Assert.That(BlackMarketRules.CanList(true, true, TransferFlag.Trade, 0, false), Is.False);
        Assert.That(BlackMarketRules.CanList(false, true, TransferFlag.Trade, 0, true), Is.False);
        Assert.That(BlackMarketRules.CanList(false, true, TransferFlag.None, 0, false), Is.False);
        Assert.That(BlackMarketRules.CanList(false, true, TransferFlag.LimitTrade, 1, false), Is.True);
        Assert.That(BlackMarketRules.CanList(false, false, TransferFlag.None, 0, false), Is.False);
    }

    // A written music score is not listed (CanListOnBlackMarket asks the score's text).
    [Test]
    public void FilledScoreIsNotListed() {
        Assert.That(BlackMarketRules.CanList(false, true, TransferFlag.Trade, 0, false, filledScore: true), Is.False);
        Assert.That(BlackMarketRules.CanList(false, true, TransferFlag.Trade, 0, false, filledScore: false), Is.True);
    }

    // BlackMarket 0x005F mode 5: i64 listing id, i32 count.
    [TestCase(1, 5, true)]
    [TestCase(5, 5, true)]
    [TestCase(6, 5, false)]
    [TestCase(0, 5, false)]
    [TestCase(-3, 5, false)] // a negative count paid the buyer
    public void PurchasePacket(int count, int listed, bool expected) {
        var writer = new ByteWriter();
        writer.WriteShort(0x005F);
        writer.WriteByte(5);
        writer.WriteLong(9001);
        writer.WriteInt(count);
        var packet = new ByteReader(writer.ToArray(), 2);
        Assert.That(packet.ReadByte(), Is.EqualTo(5));
        Assert.That(packet.ReadLong(), Is.EqualTo(9001));
        int readCount = packet.ReadInt();
        Assert.That(packet.Available, Is.EqualTo(0));
        Assert.That(BlackMarketRules.IsPurchaseCount(readCount, listed), Is.EqualTo(expected));
    }

    [Test]
    public void OwnAccountListing() {
        Assert.That(BlackMarketRules.IsOwnListing(4, 4), Is.True);
        Assert.That(BlackMarketRules.IsOwnListing(4, 5), Is.False);
    }

    // Whole mesos, cut: the first two are recorded sales. The product of a total at the end of a long does not overflow.
    [TestCase(42490L, 500, 2124L)]
    [TestCase(9999999L, 500, 499999L)]
    [TestCase(1200L, 150, 18L)]
    [TestCase(19L, 500, 0L)]
    [TestCase(1200L, 0, 0L)]
    [TestCase(16777217L, 10000, 16777217L)]
    [TestCase(long.MaxValue, 1000, 922337203685477580L)]
    public void SaleFee(long total, int rate, long expected) {
        Assert.That(BlackMarketRules.SaleFee(total, rate), Is.EqualTo(expected));
    }

    [TestCase(6000000L, 20, 1200000L)]
    [TestCase(28000L, 20, 5600L)]
    [TestCase(16777219L, 20, 3355443L)]
    [TestCase(4L, 20, 0L)]
    [TestCase(long.MaxValue, 20, 1844674407370955161L)]
    public void PremiumFeeDiscount(long fee, int percent, long expected) {
        Assert.That(BlackMarketRules.PremiumFeeDiscount(fee, percent), Is.EqualTo(expected));
    }
}
