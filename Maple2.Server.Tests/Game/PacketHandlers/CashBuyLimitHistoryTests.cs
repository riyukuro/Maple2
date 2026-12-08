using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Cash buy-limit history (Cash 0x00AD modes 0xC9 full list and 0xCA one row).
// Wire formats: CCashMarketMan::OnCash (cashinventorybag.cpp:325-328, :528-567),
// CMarketBuyLimitHistory::Read (@0x140268e70, unit_140268b20_marketbuylimithistory.cpp:81),
// CDBMarketBuyLimitHistory::Read (@0x140268a00, unit_140268010_sharedstatemap.cpp:215).
[NonParallelizable]
public class CashBuyLimitHistoryTests {
    private const byte ModeProducts = 0;
    private const byte ModeBuy = 2;
    private const byte ModeGift = 3;
    private const byte ModeRefund = 4;
    private const byte ModeBuyLimitHistory = 0xC9;
    private const byte ModeBuyLimitUpdate = 0xCA;
    private const int ErrorBuyLimit = 4; // 0xa7e s_cashshop_err_purchase_sale_count_over / 0xa9c s_cashshop_err_gift_sale_count_over
    private const long Open = 1430406000;
    private const long Forever = 4102412399;

    private TestGameSession test = null!;
    private CashHandler handler = null!;
    private GameSession session => test.Session;

    private readonly record struct WireHistoryEntry(
        long AccountId, long CharacterId, byte Type, int ProductId, int Count, long[] ItemUids);

    private readonly record struct WireHistoryRow(
        long AccountId, long CharacterId, byte Type, int ProductId, int Count, long ItemUid);

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        foreach (int itemId in CashTestCatalog.Products.Select(product => product.ItemId).Distinct()) {
            test.Register(TestGameSession.Metadata(itemId, slotMax: 10));
        }
        test.Start();
        handler = new CashHandler();
        Target.CashTestCatalog = true;
        session.Currency.Meret = 500_000;
        CashTestCatalog.ResetStock();
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() {
        Target.CashTestCatalog = false;
        CashTestCatalog.ResetStock();
    }

    private void Send(GameSession target, byte command, Action<ByteWriter>? body = null) {
        handler.Handle(target, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            body?.Invoke(writer);
        }));
    }

    private void Buy(GameSession target, int productId, int quantity = 1) => Send(target, ModeBuy, writer => {
        writer.WriteInt(productId);
        writer.WriteInt(quantity);
    });

    private void Gift(GameSession target, int productId, int quantity, string receiver, string message = "hi") => Send(target, ModeGift, writer => {
        writer.WriteInt(productId);
        writer.WriteInt(quantity);
        writer.WriteUnicodeString(receiver);
        writer.WriteUnicodeString(message);
    });

    private void Refund(GameSession target, int serial, int subId, int count) => Send(target, ModeRefund, writer => {
        writer.WriteInt(serial);
        writer.WriteInt(subId);
        writer.WriteInt(count);
    });

    private TestGameSession SecondCharacterOnSameAccount() {
        var second = new TestGameSession(test.Options, accountId: test.AccountId);
        foreach (int itemId in CashTestCatalog.Products.Select(product => product.ItemId).Distinct()) {
            second.Register(TestGameSession.Metadata(itemId, slotMax: 10));
        }
        second.Start();
        second.Session.Currency.Meret = 500_000;
        second.TakeSent();
        return second;
    }

    private long MakeFriend(long accountId, string name) {
        using GameStorage.Request db = test.Storage.Context();
        var friend = new Character { AccountId = accountId, Name = name, Mastery = new Mastery() };
        friend.ReturnMaps.Push(2000062);
        return db.CreateCharacter(friend)!.Id;
    }

    private int StoredHistoryCount() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.CashBuyLimitHistory.AsNoTracking().Count(row => row.AccountId == test.AccountId);
    }

    private static List<byte[]> CashPackets(TestGameSession t) =>
        t.TakeSent().Where(packet => BitConverter.ToUInt16(packet, 0) == (ushort) SendOp.Cash).ToList();

    private static byte CashMode(byte[] packet) => packet[2];

    private static List<WireHistoryEntry> ReadHistoryPacket(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeBuyLimitHistory));
        int count = r.ReadInt();
        var entries = new List<WireHistoryEntry>(count);
        for (int i = 0; i < count; i++) {
            byte has = r.ReadByte();
            if (has == 0) {
                continue;
            }
            long accountId = r.ReadLong();
            long characterId = r.ReadLong();
            byte type = r.ReadByte();
            int productId = r.ReadInt();
            int bought = r.ReadInt();
            int uidCount = r.ReadInt();
            var uids = new long[uidCount];
            for (int j = 0; j < uidCount; j++) {
                uids[j] = r.ReadLong();
            }
            entries.Add(new WireHistoryEntry(accountId, characterId, type, productId, bought, uids));
        }
        Assert.That(r.Available, Is.Zero, "unexpected trailing bytes in 0xC9 buy-limit history packet");
        return entries;
    }

    private static WireHistoryRow ReadUpdatePacket(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeBuyLimitUpdate));
        var row = new WireHistoryRow(
            AccountId: r.ReadLong(),
            CharacterId: r.ReadLong(),
            Type: r.ReadByte(),
            ProductId: r.ReadInt(),
            Count: r.ReadInt(),
            ItemUid: r.ReadLong());
        Assert.That(r.Available, Is.Zero, "unexpected trailing bytes in 0xCA buy-limit update packet");
        return row;
    }

    private static int ReadBuyResultOrderId(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeBuy));
        Assert.That(r.ReadInt(), Is.EqualTo(1));
        return r.ReadInt();
    }

    private static int ReadBuyErrorCode(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeBuy));
        int code = r.ReadInt();
        Assert.That(r.Available, Is.Zero);
        return code;
    }

    private static (int Code, string Receiver) ReadGiftResult(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeGift));
        int code = r.ReadInt();
        string receiver = r.ReadUnicodeString();
        Assert.That(r.Available, Is.Zero);
        return (code, receiver);
    }

    private static Dictionary<int, (byte LimitType, int LimitTotal, int LimitSold)> ReadSaleLimits(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeProducts));
        int count = r.ReadInt();
        var result = new Dictionary<int, (byte, int, int)>(count);
        for (int i = 0; i < count; i++) {
            int id = r.ReadInt();
            r.ReadInt(); // sale price
            r.ReadInt(); // product sn
            r.ReadUnicodeString(); // name
            r.ReadInt(); // item id
            r.ReadByte(); // rarity
            r.ReadLong(); // price
            r.ReadLong(); // sale price
            r.ReadByte(); // sale tag
            r.ReadByte(); // cat a
            r.ReadByte(); // cat b
            r.ReadInt(); // slot
            r.ReadInt(); // page
            r.ReadBool(); // gift
            r.ReadBool(); // refund
            r.ReadLong(); // list time
            r.ReadLong(); // start
            r.ReadLong(); // end
            byte limitType = r.ReadByte();
            int limitTotal = r.ReadInt();
            int limitSold = r.ReadInt();
            result[id] = (limitType, limitTotal, limitSold);
        }
        Assert.That(r.Available, Is.Zero);
        return result;
    }

    [Test]
    public void OpenShop_SendsBuyLimitHistoryPacket() {
        Send(session, ModeProducts);

        List<byte[]> sent = CashPackets(test);
        byte[]? historyPacket = sent.FirstOrDefault(packet => CashMode(packet) == ModeBuyLimitHistory);
        Assert.That(historyPacket, Is.Not.Null, "Cash shop open (mode 0) must send a 0xC9 buy-limit history packet");
        Assert.That(ReadHistoryPacket(historyPacket!), Is.Empty);
    }

    [Test]
    public void Off_CatalogDisabledDoesNotSendBuyLimitHistory() {
        Target.CashTestCatalog = false;
        Send(session, ModeProducts);

        List<byte[]> sent = CashPackets(test);
        Assert.Multiple(() => {
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(CashMode(sent[0]), Is.EqualTo(ModeProducts));
        });
    }

    [Test]
    public void BuyLimitedProduct_SendsUpdateRowsPersistsHistoryAndRefusesOverLimit() {
        CashProduct limited = CashTestCatalog.Find(90000002)!;
        var expectedUids = new List<long>();

        for (int i = 1; i <= 3; i++) {
            Buy(session, limited.Id);
            List<byte[]> sent = CashPackets(test);
            byte[]? updatePacket = sent.FirstOrDefault(packet => CashMode(packet) == ModeBuyLimitUpdate);
            Assert.That(updatePacket, Is.Not.Null, $"buy #{i} of limited product must emit a 0xCA row");

            int orderId = ReadBuyResultOrderId(sent[0]);
            expectedUids.Add(orderId);
            WireHistoryRow row = ReadUpdatePacket(updatePacket!);
            Assert.Multiple(() => {
                Assert.That(row.AccountId, Is.EqualTo(test.AccountId));
                Assert.That(row.CharacterId, Is.EqualTo(test.CharacterId));
                Assert.That(row.Type, Is.EqualTo((byte) CashBuyLimitType.Character), "character-scoped limit uses type 2");
                Assert.That(row.ProductId, Is.EqualTo(limited.Id));
                Assert.That(row.Count, Is.EqualTo(1));
                Assert.That(row.ItemUid, Is.EqualTo(orderId));
            });
        }

        // Simulate a server restart clearing in-memory catalog stock: persisted DB history still holds 3 buys.
        CashTestCatalog.ResetStock();

        Send(session, ModeProducts);
        List<byte[]> openSent = CashPackets(test);
        Assert.That(openSent, Has.Count.EqualTo(2));
        Assert.That(CashMode(openSent[0]), Is.EqualTo(ModeBuyLimitHistory));
        Assert.That(CashMode(openSent[1]), Is.EqualTo(ModeProducts));

        List<WireHistoryEntry> entries = ReadHistoryPacket(openSent[0]);
        Assert.That(entries, Has.Count.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(entries[0].AccountId, Is.EqualTo(test.AccountId));
            Assert.That(entries[0].CharacterId, Is.EqualTo(test.CharacterId));
            Assert.That(entries[0].Type, Is.EqualTo((byte) CashBuyLimitType.Character));
            Assert.That(entries[0].ProductId, Is.EqualTo(limited.Id));
            Assert.That(entries[0].Count, Is.EqualTo(3));
            Assert.That(entries[0].ItemUids, Is.EqualTo(expectedUids.ToArray()));
        });

        // SaleProducts (mode 0) also reports LimitSold = 3 so the dialog marks 90000002 sold out after restart.
        Dictionary<int, (byte LimitType, int LimitTotal, int LimitSold)> saleLimits = ReadSaleLimits(openSent[1]);
        Assert.That(saleLimits[limited.Id], Is.EqualTo(((byte) 3, 3, 3)));

        long meretsBeforeRefusal = session.Currency.Meret;
        Buy(session, limited.Id);
        List<byte[]> refusedSent = CashPackets(test);
        Assert.Multiple(() => {
            Assert.That(refusedSent, Has.Count.EqualTo(1));
            Assert.That(ReadBuyErrorCode(refusedSent[0]), Is.EqualTo(ErrorBuyLimit));
            Assert.That(session.Currency.Meret, Is.EqualTo(meretsBeforeRefusal));
            Assert.That(StoredHistoryCount(), Is.EqualTo(3));
        });
    }

    [Test]
    public void CharacterScopedLimit_IsIndependentPerCharacterOnSameAccount() {
        var product = new CashProduct(91000001, 20300006, "Char Limited", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Character, 2);
        handler.Catalog = () => [product];

        Buy(session, product.Id, 2);
        List<byte[]> firstSent = CashPackets(test);
        Assert.That(ReadUpdatePacket(firstSent[^1]).Type, Is.EqualTo((byte) CashBuyLimitType.Character));

        // First character is now blocked.
        Buy(session, product.Id, 1);
        Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit));

        // Second character on the same account sees empty history and can still buy up to 2.
        TestGameSession alt = SecondCharacterOnSameAccount();
        Assert.That(alt.CharacterId, Is.Not.EqualTo(test.CharacterId));
        Send(alt.Session, ModeProducts);
        List<byte[]> altOpen = CashPackets(alt);
        Assert.That(ReadHistoryPacket(altOpen[0]), Is.Empty);

        Buy(alt.Session, product.Id, 1);
        List<byte[]> altBuy = CashPackets(alt);
        WireHistoryRow altRow = ReadUpdatePacket(altBuy[^1]);
        Assert.Multiple(() => {
            Assert.That(altRow.AccountId, Is.EqualTo(test.AccountId));
            Assert.That(altRow.CharacterId, Is.EqualTo(alt.CharacterId));
            Assert.That(altRow.Type, Is.EqualTo((byte) CashBuyLimitType.Character));
            Assert.That(altRow.Count, Is.EqualTo(1));
        });
    }

    [Test]
    public void AccountScopedLimit_IsSharedAcrossCharactersOnSameAccount() {
        var product = new CashProduct(91000002, 20300006, "Account Limited", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Account, 2);
        handler.Catalog = () => [product];

        Buy(session, product.Id, 1);
        List<byte[]> firstSent = CashPackets(test);
        int firstOrderId = ReadBuyResultOrderId(firstSent[0]);
        WireHistoryRow firstRow = ReadUpdatePacket(firstSent[^1]);
        Assert.That(firstRow.Type, Is.EqualTo((byte) CashBuyLimitType.Account));

        // Second character on the same account sees the first character's purchase in 0xC9.
        TestGameSession alt = SecondCharacterOnSameAccount();
        Assert.That(alt.CharacterId, Is.Not.EqualTo(test.CharacterId));
        Send(alt.Session, ModeProducts);
        List<byte[]> altOpen = CashPackets(alt);
        List<WireHistoryEntry> altEntries = ReadHistoryPacket(altOpen[0]);
        Assert.That(altEntries, Has.Count.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(altEntries[0].AccountId, Is.EqualTo(test.AccountId));
            Assert.That(altEntries[0].Type, Is.EqualTo((byte) CashBuyLimitType.Account));
            Assert.That(altEntries[0].ProductId, Is.EqualTo(product.Id));
            Assert.That(altEntries[0].Count, Is.EqualTo(1));
            Assert.That(altEntries[0].ItemUids, Is.EqualTo(new long[] { firstOrderId }));
        });

        // Second character buys the second (final) piece.
        Buy(alt.Session, product.Id, 1);
        List<byte[]> altBuy = CashPackets(alt);
        int secondOrderId = ReadBuyResultOrderId(altBuy[0]);
        Assert.That(ReadUpdatePacket(altBuy[^1]).Type, Is.EqualTo((byte) CashBuyLimitType.Account));

        // First character is now refused because the shared account limit of 2 is reached.
        Buy(session, product.Id, 1);
        Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit));

        // Opening shop on first character reports Count = 2 with both item uids.
        Send(session, ModeProducts);
        List<WireHistoryEntry> finalEntries = ReadHistoryPacket(CashPackets(test)[0]);
        Assert.Multiple(() => {
            Assert.That(finalEntries.Single().Count, Is.EqualTo(2));
            Assert.That(finalEntries.Single().ItemUids, Is.EqualTo(new long[] { firstOrderId, secondOrderId }));
        });
    }

    [Test]
    public void ResetRules_ReuseVipGoodsWindowStart_DayWeekMonthAndDefault() {
        // Thursday 2026-06-04 23:59:00 local time (one minute before Friday midnight weekly & daily reset).
        var beforeReset = new DateTimeOffset(new DateTime(2026, 6, 4, 23, 59, 0, DateTimeKind.Local));
        var dailyProduct = new CashProduct(91000010, 20300006, "Daily", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Character, 1, BuyLimitResetType: ResetType.Day);
        var weeklyProduct = new CashProduct(91000011, 20300006, "Weekly", 1000, 1000, 0, 2, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Account, 1, BuyLimitResetType: ResetType.Week);
        var monthlyProduct = new CashProduct(91000012, 20300006, "Monthly", 1000, 1000, 0, 3, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Account, 1, BuyLimitResetType: ResetType.Month);
        var permanentProduct = new CashProduct(91000013, 20300006, "Permanent", 1000, 1000, 0, 4, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Character, 1, BuyLimitResetType: ResetType.Default);

        handler.Catalog = () => [dailyProduct, weeklyProduct, monthlyProduct, permanentProduct];
        handler.UtcNow = () => beforeReset;

        foreach (CashProduct p in handler.Catalog()) {
            Buy(session, p.Id, 1);
            Assert.That(CashPackets(test), Has.Count.EqualTo(4), $"initial buy of {p.Name}");
            Buy(session, p.Id, 1);
            Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit), $"second buy of {p.Name} refused in same window");
        }

        // Cross Friday 00:00:00 local time: Day and Week reset; Month and Default stay blocked.
        handler.UtcNow = () => new DateTimeOffset(new DateTime(2026, 6, 5, 0, 0, 0, DateTimeKind.Local));
        Send(session, ModeProducts);
        List<WireHistoryEntry> afterFriday = ReadHistoryPacket(CashPackets(test)[0]);
        Assert.That(afterFriday.Select(e => e.ProductId), Is.EqualTo(new[] { monthlyProduct.Id, permanentProduct.Id }));

        Buy(session, dailyProduct.Id, 1);
        Assert.That(CashPackets(test), Has.Count.EqualTo(4), "daily limit reset at midnight");
        Buy(session, weeklyProduct.Id, 1);
        Assert.That(CashPackets(test), Has.Count.EqualTo(4), "weekly limit reset at Friday midnight");
        Buy(session, monthlyProduct.Id, 1);
        Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit), "monthly limit still active in June");
        Buy(session, permanentProduct.Id, 1);
        Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit), "permanent limit never resets");

        // Cross July 1 00:00:00 local time: Month resets too; only Default remains blocked.
        handler.UtcNow = () => new DateTimeOffset(new DateTime(2026, 7, 1, 0, 0, 0, DateTimeKind.Local));
        Send(session, ModeProducts);
        List<WireHistoryEntry> afterMonth = ReadHistoryPacket(CashPackets(test)[0]);
        Assert.That(afterMonth.Select(e => e.ProductId), Is.EqualTo(new[] { permanentProduct.Id }));

        Buy(session, monthlyProduct.Id, 1);
        Assert.That(CashPackets(test), Has.Count.EqualTo(4), "monthly limit reset on the 1st");
        Buy(session, permanentProduct.Id, 1);
        Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit));
    }

    [Test]
    public void GiftLimitedProduct_CountsTowardLimitSendsUpdateAndRefusesWithCode4() {
        MakeFriend(999001, "Friend");
        var product = new CashProduct(91000020, 20300006, "Gift Limited", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Account, 2);
        handler.Catalog = () => [product];

        Gift(session, product.Id, 2, "Friend");
        List<byte[]> sent = CashPackets(test);
        Assert.That(sent, Has.Count.EqualTo(3), "limited gift sends GiftResult, Balance, and 0xCA BuyLimitUpdate");
        Assert.That(ReadGiftResult(sent[0]), Is.EqualTo((1, "Friend")));
        WireHistoryRow update = ReadUpdatePacket(sent[2]);
        Assert.Multiple(() => {
            Assert.That(update.AccountId, Is.EqualTo(test.AccountId));
            Assert.That(update.Type, Is.EqualTo((byte) CashBuyLimitType.Account));
            Assert.That(update.ProductId, Is.EqualTo(product.Id));
            Assert.That(update.Count, Is.EqualTo(2));
            Assert.That(update.ItemUid, Is.GreaterThan(0));
        });

        long meretsBefore = session.Currency.Meret;
        Gift(session, product.Id, 1, "Friend");
        List<byte[]> refused = CashPackets(test);
        Assert.Multiple(() => {
            Assert.That(refused, Has.Count.EqualTo(1));
            Assert.That(ReadGiftResult(refused[0]), Is.EqualTo((ErrorBuyLimit, "Friend")));
            Assert.That(session.Currency.Meret, Is.EqualTo(meretsBefore));
        });
    }

    [Test]
    public void RefundLimitedProduct_DecrementsHistoryAndResendsFullHistoryPacket() {
        var product = new CashProduct(91000030, 20300006, "Refundable Limited", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Character, 2);
        handler.Catalog = () => [product];

        Buy(session, product.Id, 2);
        List<byte[]> buySent = CashPackets(test);
        int serial = ReadBuyResultOrderId(buySent[0]);

        // At limit 2/2: next buy refused.
        Buy(session, product.Id, 1);
        Assert.That(ReadBuyErrorCode(CashPackets(test).Single()), Is.EqualTo(ErrorBuyLimit));

        // Partial refund of 1: count drops to 1, 0xC9 resent with Count = 1, and buying 1 succeeds again.
        Refund(session, serial, 1, 1);
        List<byte[]> partialRefund = CashPackets(test);
        Assert.That(partialRefund, Has.Count.EqualTo(4));
        List<WireHistoryEntry> afterPartial = ReadHistoryPacket(partialRefund[3]);
        Assert.Multiple(() => {
            Assert.That(afterPartial, Has.Count.EqualTo(1));
            Assert.That(afterPartial[0].Count, Is.EqualTo(1));
            Assert.That(afterPartial[0].ItemUids, Is.EqualTo(new long[] { serial }));
        });

        Buy(session, product.Id, 1);
        Assert.That(CashPackets(test), Has.Count.EqualTo(4));
    }

    [Test]
    public void StoreFailure_RollsBackBuyLimitRecordAndSendsNoUpdate() {
        CashProduct limited = CashTestCatalog.Find(90000002)!;
        test.FailSave = _ => true;

        Buy(session, limited.Id, 1);
        test.FailSave = null;

        List<byte[]> sent = CashPackets(test);
        Assert.Multiple(() => {
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(ReadBuyErrorCode(sent[0]), Is.EqualTo(0));
            Assert.That(StoredHistoryCount(), Is.Zero);
            Assert.That(CashTestCatalog.Remaining(limited), Is.EqualTo(3));
        });
    }

    [Test]
    public void ConcurrentBuyAtPersonalLimit_ReChecksUnderLockUndoesBeforeReleaseAndReturnsCode4() {
        var product = new CashProduct(91000040, 20300006, "Race Limited", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, (byte) CashBuyLimitType.Account, 1);
        handler.Catalog = () => [product];
        long meretsAtStart = session.Currency.Meret;
        long meretsAtRelease = -1;

        // Pre-check passes while count is 0; right as the account lock is acquired, a competing buy commits the 1st row.
        test.World.OnAcquire = () => {
            using GameStorage.Request db = test.Storage.Context();
            db.CreateCashBuyLimitRecord(new CashBuyLimitRecord {
                AccountId = test.AccountId,
                CharacterId = test.CharacterId + 99,
                LimitType = CashBuyLimitType.Account,
                ProductId = product.Id,
                Count = 1,
                ItemUid = 5555,
                PurchaseTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            });
        };
        test.World.OnRelease = () => meretsAtRelease = session.Currency.Meret;

        Buy(session, product.Id, 1);
        test.World.OnAcquire = null;
        test.World.OnRelease = null;

        List<byte[]> allSent = test.TakeSent();
        List<byte[]> cashSent = allSent.Where(packet => TestGameSession.Op(packet) == SendOp.Cash).ToList();
        Assert.Multiple(() => {
            Assert.That(meretsAtRelease, Is.EqualTo(meretsAtStart), "merets must be returned before account lock release");
            Assert.That(session.Currency.Meret, Is.EqualTo(meretsAtStart));
            Assert.That(cashSent, Has.Count.EqualTo(1));
            Assert.That(ReadBuyErrorCode(cashSent[0]), Is.EqualTo(ErrorBuyLimit));
            Assert.That(StoredHistoryCount(), Is.EqualTo(1));
        });
    }

    // A LimitType 3 product with a personal cap above its stock: the client only tests LimitSold >= LimitTotal
    // (uicashshopdialog.cpp:862), so a character who bought LimitTotal (3) but not the cap (5) must not see the row
    // sold out; at the cap it is sold out for that character.
    [Test]
    public void SaleProducts_StockBelowPersonalCap_SoldOutOnlyAtTheCap() {
        var product = new CashProduct(91000050, 20300006, "Stock Below Cap", 1000, 1000, 0, 1, 1, true, true,
            Open, Forever, 3, 3, BuyLimitType: CashBuyLimitType.Character, BuyLimitMax: 5);

        (byte, int, int) Limits(int bought) =>
            ReadSaleLimits(CashPacket.Products([product], new Dictionary<int, int> { [product.Id] = bought }).ToArray())[product.Id];

        Assert.Multiple(() => {
            Assert.That(Limits(3), Is.EqualTo(((byte) 3, 3, 0)), "3 bought, cap 5, 3 in stock: not sold out");
            Assert.That(Limits(4), Is.EqualTo(((byte) 3, 3, 0)), "4 bought, cap 5: not sold out");
            Assert.That(Limits(5), Is.EqualTo(((byte) 3, 3, 3)), "at the cap: sold out for this character");
        });
    }

    private static readonly string[] HistoryColumns =
        ["Id", "AccountId", "CharacterId", "LimitType", "ProductId", "Count", "ItemUid", "PurchaseTime"];

    private static GameStorage RelationalStorage(CashInventoryTests.SqlRecorder recorder, CashInventoryTests.FakeRelationalConnection conn) {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseMySql(conn, new MySqlServerVersion(new Version(8, 0, 32)))
            .AddInterceptors(recorder)
            .Options;
        var storage = (GameStorage) RuntimeHelpers.GetUninitializedObject(typeof(GameStorage));
        typeof(GameStorage).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(storage, options);
        typeof(GameStorage).GetField("logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(storage, NullLogger<GameStorage>.Instance);
        return storage;
    }

    // The fake reader returns no row; a SQL SUM wants one and EF throws then. Only the statement sent is checked.
    private static void SendOnly(Action read) {
        try {
            read();
        } catch (InvalidOperationException) { }
    }

    // In a purchase transaction on MySQL the count must be a locking read (FOR UPDATE): a plain SELECT reads the
    // REPEATABLE READ snapshot, which misses another session's buy committed after the snapshot opened.
    [Test]
    public void GetCashBuyLimitCount_InTransactionOnRelationalProvider_IssuesSelectForUpdate() {
        var recorder = new CashInventoryTests.SqlRecorder(HistoryColumns);
        using var conn = new CashInventoryTests.FakeRelationalConnection();
        using GameStorage.Request db = RelationalStorage(recorder, conn).Context();

        db.BeginTransaction();
        recorder.Commands.Clear();
        SendOnly(() => db.GetCashBuyLimitCount(test.AccountId, test.CharacterId, CashBuyLimitType.Character, 90000002, 0));

        Assert.That(recorder.Commands, Has.Count.EqualTo(1));
        Assert.That(recorder.Commands[0], Does.Contain("FOR UPDATE").And.Contain("`cash-buy-limit-history`"));
    }

    [Test]
    public void GetCashBuyLimitCount_OutsideTransaction_IsAPlainRead() {
        var recorder = new CashInventoryTests.SqlRecorder();
        using var conn = new CashInventoryTests.FakeRelationalConnection();
        using GameStorage.Request db = RelationalStorage(recorder, conn).Context();

        SendOnly(() => db.GetCashBuyLimitCount(test.AccountId, test.CharacterId, CashBuyLimitType.Account, 90000002, 0));

        Assert.That(recorder.Commands, Has.Count.EqualTo(1));
        Assert.That(recorder.Commands[0], Does.Contain("`cash-buy-limit-history`").And.Not.Contain("FOR UPDATE"));
    }

    [Test]
    public void WireFormat_MatchesClientReadersByteForByte() {
        byte[] historyBytes = CashPacket.BuyLimitHistory([
            new CashBuyLimitHistoryEntry(10, 20, CashBuyLimitType.Account, 500, 2, [1001L, 1002L]),
            new CashBuyLimitHistoryEntry(10, 20, CashBuyLimitType.Character, 600, 1, [1003L]),
        ]).ToArray();
        List<WireHistoryEntry> parsed = ReadHistoryPacket(historyBytes);
        Assert.Multiple(() => {
            Assert.That(parsed, Has.Count.EqualTo(2));
            Assert.That((parsed[0].AccountId, parsed[0].CharacterId, parsed[0].Type, parsed[0].ProductId, parsed[0].Count),
                Is.EqualTo((10L, 20L, (byte) 1, 500, 2)));
            Assert.That(parsed[0].ItemUids, Is.EqualTo(new[] { 1001L, 1002L }));
            Assert.That((parsed[1].AccountId, parsed[1].CharacterId, parsed[1].Type, parsed[1].ProductId, parsed[1].Count),
                Is.EqualTo((10L, 20L, (byte) 2, 600, 1)));
            Assert.That(parsed[1].ItemUids, Is.EqualTo(new[] { 1003L }));
        });

        byte[] rowBytes = CashPacket.BuyLimitUpdate(
            new CashBuyLimitHistoryRow(10, 20, CashBuyLimitType.Character, 600, 1, 1004L)).ToArray();
        WireHistoryRow parsedRow = ReadUpdatePacket(rowBytes);
        Assert.That(parsedRow, Is.EqualTo(new WireHistoryRow(10, 20, 2, 600, 1, 1004L)));
    }
}
