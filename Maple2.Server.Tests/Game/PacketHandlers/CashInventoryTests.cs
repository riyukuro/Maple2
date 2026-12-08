using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Items;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Cash inventory (mode 5) and buy tracking (mode 2).
// Wire formats follow CCashMarketMan::OnCash (cashinventorybag.cpp:304) and CCashInventoryProduct::Read (cashproductdata.cpp:215).
[NonParallelizable]
public class CashInventoryTests {
    private const byte ModeBuy = 2;
    private const byte ModeGift = 3;
    private const byte ModeRefund = 4;
    private const byte ModeInventory = 5;
    private const byte ModeAcceptGift = 6;
    private const byte ModePickup = 7;

    private TestGameSession test = null!;
    private CashHandler handler = null!;
    private GameSession session => test.Session;

    private readonly record struct WireProductData(
        int ProductId, string Name, int ItemId, byte Rarity, long Price, long SalePrice,
        byte SaleTag, byte CatA, byte CatB, int Slot, int Page, bool GiftAllowed, bool Refundable,
        long ListTime, long Start, long End, byte LimitType, int LimitTotal, int LimitSold);

    private readonly record struct WireInventoryRow(
        int SubId, int Serial, int ProductId, int Quantity, byte Flags,
        string SenderName, string GiftMessage, WireProductData Data);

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

    private void Buy(int productId, int quantity = 1) => Send(session, ModeBuy, writer => {
        writer.WriteInt(productId);
        writer.WriteInt(quantity);
    });

    private void RequestInventory(GameSession target, int page) => Send(target, ModeInventory, writer => writer.WriteInt(page));

    private void Refund(GameSession target, int serial, int subId, int count = 1) => Send(target, ModeRefund, writer => {
        writer.WriteInt(serial);
        writer.WriteInt(subId);
        writer.WriteInt(count);
    });

    private void Pickup(GameSession target, int serial, int subId, int count = 1, byte flag = 0) => Send(target, ModePickup, writer => {
        writer.WriteInt(serial);
        writer.WriteInt(subId);
        writer.WriteInt(count);
        writer.WriteByte(flag);
    });

    private void Gift(int productId, int quantity, string receiver, string message) => Send(session, ModeGift, writer => {
        writer.WriteInt(productId);
        writer.WriteInt(quantity);
        writer.WriteUnicodeString(receiver);
        writer.WriteUnicodeString(message);
    });

    private void AcceptGift(GameSession target, int serial, int subId) => Send(target, ModeAcceptGift, writer => {
        writer.WriteInt(serial);
        writer.WriteInt(subId);
    });

    private static void FillBag(GameSession target, int itemId) {
        var tabs = (Dictionary<InventoryType, ItemCollection>) typeof(InventoryManager)
            .GetField("tabs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(target.Item.Inventory)!;
        InventoryType type = new Item(TestGameSession.Metadata(itemId), 1, 1).Inventory;
        tabs[type] = new ItemCollection(0);
    }

    private long StoredMeret() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Account.AsNoTracking().Single(row => row.Id == test.AccountId).Currency.Meret;
    }

    private static List<byte[]> CashPackets(TestGameSession t) =>
        t.TakeSent().Where(packet => BitConverter.ToUInt16(packet, 0) == (ushort) SendOp.Cash).ToList();

    private static (int Code, int Page, List<WireInventoryRow> Rows) ReadInventoryPacket(byte[] packet) {
        var r = new ByteReader(packet, 0);
        Assert.That(r.ReadShort(), Is.EqualTo((short) SendOp.Cash));
        Assert.That(r.ReadByte(), Is.EqualTo(ModeInventory));
        int code = r.ReadInt();
        if (code != 1) {
            Assert.That(r.Available, Is.Zero);
            return (code, 0, []);
        }
        int page = r.ReadInt();
        int count = r.ReadInt();
        var rows = new List<WireInventoryRow>(count);
        for (int i = 0; i < count; i++) {
            int subId = r.ReadInt();
            int serial = r.ReadInt();
            int productId = r.ReadInt();
            int quantity = r.ReadInt();
            byte flags = r.ReadByte();
            string sender = r.ReadUnicodeString();
            string message = r.ReadUnicodeString();
            var data = new WireProductData(
                ProductId: r.ReadInt(),
                Name: r.ReadUnicodeString(),
                ItemId: r.ReadInt(),
                Rarity: r.ReadByte(),
                Price: r.ReadLong(),
                SalePrice: r.ReadLong(),
                SaleTag: r.ReadByte(),
                CatA: r.ReadByte(),
                CatB: r.ReadByte(),
                Slot: r.ReadInt(),
                Page: r.ReadInt(),
                GiftAllowed: r.ReadBool(),
                Refundable: r.ReadBool(),
                ListTime: r.ReadLong(),
                Start: r.ReadLong(),
                End: r.ReadLong(),
                LimitType: r.ReadByte(),
                LimitTotal: r.ReadInt(),
                LimitSold: r.ReadInt());
            rows.Add(new WireInventoryRow(subId, serial, productId, quantity, flags, sender, message, data));
        }
        Assert.That(r.Available, Is.Zero, "unexpected trailing bytes in cash inventory packet");
        return (code, page, rows);
    }

    private int BagCount(GameSession target, int itemId) => target.Item.Inventory.Filter(item => item.Id == itemId).Sum(item => item.Amount);

    [Test]
    public void Buy_RecordsInventoryRowAndPushesPageMatchingClientReader() {
        CashProduct product = CashTestCatalog.Find(2)!;

        Buy(product.Id);

        List<byte[]> sent = CashPackets(test);
        Assert.That(sent, Has.Count.EqualTo(3), "Buy should send BuyResult, Balance, and Inventory page 1");

        var buyReader = new ByteReader(sent[0], 0);
        buyReader.ReadShort();
        Assert.That(buyReader.ReadByte(), Is.EqualTo(ModeBuy));
        Assert.That(buyReader.ReadInt(), Is.EqualTo(1));
        int orderId = buyReader.ReadInt();
        Assert.That(buyReader.ReadInt(), Is.EqualTo(1));
        Assert.That(buyReader.ReadInt(), Is.EqualTo(product.Id));
        Assert.That(buyReader.Available, Is.Zero);

        Assert.That(sent[1], Is.EqualTo(CashPacket.Balance(500_000 - product.SalePrice).ToArray()));

        (int code, int page, List<WireInventoryRow> rows) = ReadInventoryPacket(sent[2]);
        Assert.Multiple(() => {
            Assert.That(code, Is.EqualTo(1));
            Assert.That(page, Is.EqualTo(1));
            Assert.That(rows, Has.Count.EqualTo(1));
            WireInventoryRow row = rows[0];
            Assert.That(row.Serial, Is.EqualTo(orderId));
            Assert.That(row.SubId, Is.GreaterThan(0));
            Assert.That(row.ProductId, Is.EqualTo(product.Id));
            Assert.That(row.Quantity, Is.EqualTo(1));
            Assert.That(row.Flags, Is.EqualTo(0));
            Assert.That(row.SenderName, Is.Empty);
            Assert.That(row.GiftMessage, Is.Empty);
            Assert.That(row.Data.ProductId, Is.EqualTo(product.Id));
            Assert.That(row.Data.Name, Is.EqualTo(product.Name));
            Assert.That(row.Data.ItemId, Is.EqualTo(product.ItemId));
            Assert.That(row.Data.Rarity, Is.EqualTo(1));
            Assert.That(row.Data.Price, Is.EqualTo(product.Price));
            Assert.That(row.Data.SalePrice, Is.EqualTo(product.SalePrice));
            Assert.That(row.Data.Slot, Is.EqualTo(product.Slot));
            Assert.That(row.Data.Page, Is.EqualTo(product.Page));
            Assert.That(row.Data.GiftAllowed, Is.EqualTo(product.GiftAllowed));
            Assert.That(row.Data.Refundable, Is.EqualTo(product.Refundable));
            Assert.That(BagCount(session, product.ItemId), Is.Zero, "Buy should hold item in cash inventory until pickup");
        });
    }

    [Test]
    public void Inventory_PersistsAcrossReopenAndPaginates30NewestFirst() {
        for (int i = 0; i < 32; i++) {
            Buy(1);
        }
        test.TakeSent();

        var reopened = new TestGameSession(test.Options, accountId: test.AccountId);
        foreach (int itemId in CashTestCatalog.Products.Select(product => product.ItemId).Distinct()) {
            reopened.Register(TestGameSession.Metadata(itemId, slotMax: 10));
        }
        reopened.Start();
        reopened.TakeSent();

        RequestInventory(reopened.Session, 1);
        RequestInventory(reopened.Session, 2);
        RequestInventory(reopened.Session, 3);
        RequestInventory(reopened.Session, 0);

        List<byte[]> sent = CashPackets(reopened);
        Assert.That(sent, Has.Count.EqualTo(4));
        (_, int p1, List<WireInventoryRow> page1) = ReadInventoryPacket(sent[0]);
        (_, int p2, List<WireInventoryRow> page2) = ReadInventoryPacket(sent[1]);
        (_, int p3, List<WireInventoryRow> page3) = ReadInventoryPacket(sent[2]);
        (_, int p0, List<WireInventoryRow> page0) = ReadInventoryPacket(sent[3]);

        Assert.Multiple(() => {
            Assert.That(p1, Is.EqualTo(1));
            Assert.That(page1, Has.Count.EqualTo(30));
            Assert.That(p2, Is.EqualTo(2));
            Assert.That(page2, Has.Count.EqualTo(2));
            Assert.That(p3, Is.EqualTo(3));
            Assert.That(page3, Is.Empty);
            Assert.That(p0, Is.EqualTo(0));
            Assert.That(page0, Is.Empty);
            List<int> allSerials = page1.Concat(page2).Select(r => r.Serial).ToList();
            Assert.That(allSerials, Is.Ordered.Descending);
            Assert.That(allSerials, Is.Unique);
        });
    }

    [Test]
    public void OffMode_ReturnsEmptyPageAndDoesNotPolluteProductData() {
        Buy(1);
        test.TakeSent();
        Target.CashTestCatalog = false;

        RequestInventory(session, 1);
        (_, int page, List<WireInventoryRow> rows) = ReadInventoryPacket(CashPackets(test).Single());
        Assert.Multiple(() => {
            Assert.That(page, Is.EqualTo(1));
            Assert.That(rows, Is.Empty);
        });

        var row = new CashInventoryItem {
            Id = 55,
            SubId = 1,
            AccountId = test.AccountId,
            ProductId = 1,
            ItemId = 20300013,
            Rarity = 1,
            ProductName = "Custom",
            Price = 100,
            UnitPrice = 100,
            Quantity = 1,
            GiftAllowed = true,
            Refundable = true,
            PurchaseTime = 1_700_000_000,
        };
        WireInventoryRow wire = ReadInventoryPacket(CashPacket.Inventory(1, [row]).ToArray()).Rows.Single();
        Assert.Multiple(() => {
            Assert.That(wire.Data.Slot, Is.Zero);
            Assert.That(wire.Data.Page, Is.Zero);
            Assert.That(wire.Data.ListTime, Is.EqualTo(row.PurchaseTime));
            Assert.That(wire.Data.Start, Is.EqualTo(row.PurchaseTime));
        });
    }

    [Test]
    public void TryConsumeCashInventoryItem_IssuesSelectForUpdateOnRelationalProvider() {
        var recorder = new SqlRecorder();
        using var conn = new FakeRelationalConnection();
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseMySql(conn, new MySqlServerVersion(new Version(8, 0, 32)))
            .AddInterceptors(recorder)
            .Options;
        var storage = (GameStorage) RuntimeHelpers.GetUninitializedObject(typeof(GameStorage));
        typeof(GameStorage).GetField("options", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(storage, options);
        typeof(GameStorage).GetField("logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(storage, NullLogger<GameStorage>.Instance);

        using GameStorage.Request db = storage.Context();
        db.TryConsumeCashInventoryItem(test.AccountId, 10, 1, 1, null, out _, out _);

        Assert.That(recorder.Commands, Has.Count.GreaterThanOrEqualTo(2));
        Assert.That(recorder.Commands[0], Does.Contain("FOR UPDATE").And.Contain("`cash-inventory`"));
    }

    [Test]
    public void Refund_ReturnsMeretsRemovesRowAndReleasesStock() {
        CashProduct limited = CashTestCatalog.Find(90000002)!;
        Buy(limited.Id);
        List<byte[]> buySent = CashPackets(test);
        Assert.That(buySent, Has.Count.EqualTo(4), "limited buy emits BuyResult, Balance, Inventory, and 0xCA BuyLimitUpdate");
        WireInventoryRow row = ReadInventoryPacket(buySent[2]).Rows.Single();
        Assert.That(CashTestCatalog.Remaining(limited), Is.EqualTo(2));

        Refund(session, row.Serial, row.SubId, 1);

        List<byte[]> sent = CashPackets(test);
        Assert.That(sent, Has.Count.EqualTo(4), "limited refund emits RefundResult, Balance, Inventory, and refreshed 0xC9 BuyLimitHistory");
        var r = new ByteReader(sent[0], 0);
        r.ReadShort();
        Assert.Multiple(() => {
            Assert.That(r.ReadByte(), Is.EqualTo(ModeRefund));
            Assert.That(r.ReadInt(), Is.EqualTo(1));
            Assert.That(r.ReadInt(), Is.EqualTo(row.Serial));
            Assert.That(r.ReadInt(), Is.EqualTo(row.SubId));
            Assert.That(r.ReadInt(), Is.EqualTo(1));
            Assert.That(r.Available, Is.Zero);
            Assert.That(sent[1], Is.EqualTo(CashPacket.Balance(500_000).ToArray()));
            (_, int page, List<WireInventoryRow> afterRefund) = ReadInventoryPacket(sent[2]);
            Assert.That(page, Is.EqualTo(1));
            Assert.That(afterRefund, Is.Empty);
            Assert.That(sent[3], Is.EqualTo(CashPacket.BuyLimitHistory([]).ToArray()));
            Assert.That(session.Currency.Meret, Is.EqualTo(500_000));
            Assert.That(StoredMeret(), Is.EqualTo(500_000));
            Assert.That(CashTestCatalog.Remaining(limited), Is.EqualTo(3));
        });

        Refund(session, row.Serial, row.SubId, 1);
        Assert.That(CashPackets(test).Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(7).ToArray()) }));
    }

    [Test]
    public void Refund_NonRefundableRefusedWithCode2() {
        CashProduct nonRefundable = CashTestCatalog.Find(90000004)!;
        Buy(nonRefundable.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        Refund(session, row.Serial, row.SubId, 1);

        Assert.Multiple(() => {
            Assert.That(CashPackets(test).Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(2).ToArray()) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(500_000 - nonRefundable.SalePrice));
        });
    }

    [Test]
    public void Refund_ExpiredPast7DaysRefusedWithCode4_ExactBoundaryAllowed() {
        DateTimeOffset now = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        handler.UtcNow = () => now;

        Buy(1);
        WireInventoryRow row1 = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();
        Buy(1);
        WireInventoryRow row2 = ReadInventoryPacket(CashPackets(test)[2]).Rows.First();

        handler.UtcNow = () => now.AddSeconds(CashHandler.RefundWindowSeconds);
        Refund(session, row1.Serial, row1.SubId, 1);
        Assert.That(CashPackets(test), Has.Count.EqualTo(3));

        handler.UtcNow = () => now.AddSeconds(CashHandler.RefundWindowSeconds + 1);
        Refund(session, row2.Serial, row2.SubId, 1);
        Assert.That(CashPackets(test).Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(4).ToArray()) }));
    }

    [Test]
    public void Refund_PartialQuantityDecrementsRowAndRefundsSalePrice() {
        CashProduct discounted = CashTestCatalog.Find(90000001)!;
        Buy(discounted.Id, 3);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        Refund(session, row.Serial, row.SubId, 1);

        List<byte[]> sent = CashPackets(test);
        Assert.That(sent, Has.Count.EqualTo(3));
        WireInventoryRow remaining = ReadInventoryPacket(sent[2]).Rows.Single();
        Assert.Multiple(() => {
            Assert.That(remaining.Quantity, Is.EqualTo(2));
            Assert.That(session.Currency.Meret, Is.EqualTo(500_000 - 2L * discounted.SalePrice));
        });
    }

    [Test]
    public void Refund_OtherAccountRowRefusedWithCode7() {
        Buy(1);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        var other = new TestGameSession(test.Options);
        other.Start();
        other.TakeSent();

        Refund(other.Session, row.Serial, row.SubId, 1);

        Assert.That(CashPackets(other).Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(7).ToArray()) }));
    }

    [Test]
    public void Refund_StoreFailureUndoesMeretBeforeLockReleaseAndKeepsRow() {
        CashProduct limited = CashTestCatalog.Find(90000002)!;
        Buy(limited.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();
        long meretAfterBuy = session.Currency.Meret;

        long meretAtRelease = -1;
        test.World.OnRelease = () => meretAtRelease = session.Currency.Meret;
        test.FailSave = _ => true;

        Refund(session, row.Serial, row.SubId, 1);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(meretAtRelease, Is.EqualTo(meretAfterBuy));
            Assert.That(session.Currency.Meret, Is.EqualTo(meretAfterBuy));
            Assert.That(CashPackets(test).Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(0).ToArray()) }));
            Assert.That(CashTestCatalog.Remaining(limited), Is.EqualTo(2));
        });

        RequestInventory(session, 1);
        Assert.That(ReadInventoryPacket(CashPackets(test).Single()).Rows, Has.Count.EqualTo(1));
    }

    [Test]
    public void Refund_DoesNotCreditMeretsBeforeAccountLockOrEmitMeretPacketOnLostRace() {
        CashProduct product = CashTestCatalog.Find(2)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();
        long meretAfterBuy = session.Currency.Meret;
        long meretAtAcquire = -1;
        test.World.OnAcquire = () => {
            meretAtAcquire = session.Currency.Meret;
            using GameStorage.Request db = test.Storage.Context();
            db.TryConsumeCashInventoryItem(test.AccountId, row.Serial, row.SubId, 1, null, out _, out _);
        };

        Refund(session, row.Serial, row.SubId, 1);
        test.World.OnAcquire = null;

        List<byte[]> allSent = test.TakeSent();
        List<byte[]> cashSent = allSent.Where(packet => TestGameSession.Op(packet) == SendOp.Cash).ToList();
        Assert.Multiple(() => {
            Assert.That(meretAtAcquire, Is.EqualTo(meretAfterBuy));
            Assert.That(allSent.Where(packet => TestGameSession.Op(packet) == SendOp.Meret), Is.Empty);
            Assert.That(cashSent.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(7).ToArray()) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(meretAfterBuy));
            Assert.That(StoredMeret(), Is.EqualTo(meretAfterBuy));
        });
    }

    [Test]
    public void Pickup_DeliversItemToBagRemovesRowAndBlocksRefund() {
        CashProduct product = CashTestCatalog.Find(2)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        Pickup(session, row.Serial, row.SubId, 1, 0);

        List<byte[]> sent = CashPackets(test);
        Assert.That(sent, Has.Count.EqualTo(2));
        var r = new ByteReader(sent[0], 0);
        r.ReadShort();
        Assert.Multiple(() => {
            Assert.That(r.ReadByte(), Is.EqualTo(ModePickup));
            Assert.That(r.ReadInt(), Is.EqualTo(1));
            Assert.That(r.ReadInt(), Is.EqualTo(row.Serial));
            Assert.That(r.ReadInt(), Is.EqualTo(row.SubId));
            Assert.That(r.ReadInt(), Is.EqualTo(1));
            Assert.That(r.ReadInt(), Is.EqualTo(product.Id));
            Assert.That(r.Available, Is.Zero);
            Assert.That(ReadInventoryPacket(sent[1]).Rows, Is.Empty);
            Assert.That(BagCount(session, product.ItemId), Is.EqualTo(1));
        });

        Refund(session, row.Serial, row.SubId, 1);
        Assert.That(CashPackets(test).Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(7).ToArray()) }));
    }

    [Test]
    public void Pickup_FullBagRefusesAndKeepsRow() {
        CashProduct product = CashTestCatalog.Find(1)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        FillBag(session, product.ItemId);

        Pickup(session, row.Serial, row.SubId, 1, 0);
        Assert.That(CashPackets(test).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(CashPacket.Error(ModePickup, 0x69).ToArray()) }));

        Pickup(session, row.Serial, row.SubId, 1, 1);
        Assert.That(CashPackets(test).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(CashPacket.Error(ModePickup, 0x76).ToArray()) }));

        RequestInventory(session, 1);
        Assert.That(ReadInventoryPacket(CashPackets(test).Single()).Rows, Has.Count.EqualTo(1));
    }

    [Test]
    public void Pickup_BagFilledInsideStoreRefusedAndKeepsRow() {
        CashProduct product = CashTestCatalog.Find(1)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        test.World.OnAcquire = () => FillBag(session, product.ItemId);
        Pickup(session, row.Serial, row.SubId, 1, 0);
        test.World.OnAcquire = null;

        Assert.That(CashPackets(test).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(CashPacket.Error(ModePickup, 0x69).ToArray()) }));
        Assert.That(BagCount(session, product.ItemId), Is.Zero);
        RequestInventory(session, 1);
        Assert.That(ReadInventoryPacket(CashPackets(test).Single()).Rows, Has.Count.EqualTo(1));
    }

    [Test]
    public void Pickup_BagFilledAfterCommitFallsBackToMailOnce() {
        CashProduct product = CashTestCatalog.Find(1)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        test.World.OnRelease = () => FillBag(session, product.ItemId);
        Pickup(session, row.Serial, row.SubId, 1, 0);
        test.World.OnRelease = null;

        List<byte[]> sent = CashPackets(test);
        using GameStorage.Request db = test.Storage.Context();
        ICollection<Mail> mails = db.GetAllMail(test.CharacterId);
        Assert.Multiple(() => {
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That(sent[0], Is.EqualTo(CashPacket.PickupResult(row.Serial, row.SubId, 1, product.Id).ToArray()));
            Assert.That(ReadInventoryPacket(sent[1]).Rows, Is.Empty);
            Assert.That(BagCount(session, product.ItemId), Is.Zero);
            Assert.That(mails, Has.Count.EqualTo(1));
            Assert.That(mails.Single().Items.Select(item => (item.Id, item.Amount)), Is.EqualTo(new[] { (product.ItemId, 1) }));
            Assert.That(db.GetCashInventoryPage(test.AccountId, 1, CashHandler.InventoryPageSize), Is.Empty);
        });
    }

    [Test]
    public void Refund_RacingPickup_OnlyOneSucceeds() {
        CashProduct product = CashTestCatalog.Find(2)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();
        long meretAfterBuy = session.Currency.Meret;

        // While Refund enters TrySavePurchase, a concurrent Pickup on the same account consumes the row first.
        List<byte[]> pickupSent = [];
        test.World.OnAcquire = () => {
            test.World.OnAcquire = null;
            Task.Run(() => Pickup(session, row.Serial, row.SubId, 1, 0)).GetAwaiter().GetResult();
            pickupSent = test.TakeSent();
        };
        Refund(session, row.Serial, row.SubId, 1);

        List<byte[]> allRefundSent = test.TakeSent();
        List<byte[]> refundCash = allRefundSent.Where(p => TestGameSession.Op(p) == SendOp.Cash).ToList();
        List<byte[]> pickupCash = pickupSent.Where(p => TestGameSession.Op(p) == SendOp.Cash).ToList();
        Assert.Multiple(() => {
            Assert.That(pickupCash, Has.Count.EqualTo(2));
            Assert.That(pickupCash[0], Is.EqualTo(CashPacket.PickupResult(row.Serial, row.SubId, 1, product.Id).ToArray()));
            Assert.That(BagCount(session, product.ItemId), Is.EqualTo(1));
            Assert.That(refundCash.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(7).ToArray()) }));
            Assert.That(allRefundSent.Where(p => TestGameSession.Op(p) == SendOp.Meret), Is.Empty);
            Assert.That(session.Currency.Meret, Is.EqualTo(meretAfterBuy));
            Assert.That(StoredMeret(), Is.EqualTo(meretAfterBuy));
        });
    }

    [Test]
    public void Pickup_RacingRefund_OnlyOneSucceeds() {
        CashProduct product = CashTestCatalog.Find(2)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        // While Pickup enters TrySavePurchase, a concurrent Refund on the same account consumes the row first.
        List<byte[]> refundSent = [];
        test.World.OnAcquire = () => {
            test.World.OnAcquire = null;
            Task.Run(() => Refund(session, row.Serial, row.SubId, 1)).GetAwaiter().GetResult();
            refundSent = test.TakeSent();
        };
        Pickup(session, row.Serial, row.SubId, 1, 0);

        List<byte[]> pickupCash = CashPackets(test);
        List<byte[]> refundCash = refundSent.Where(p => TestGameSession.Op(p) == SendOp.Cash).ToList();
        Assert.Multiple(() => {
            Assert.That(refundCash, Has.Count.EqualTo(3));
            Assert.That(refundCash[0], Is.EqualTo(CashPacket.RefundResult(row.Serial, row.SubId, 1).ToArray()));
            Assert.That(pickupCash.Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(CashPacket.PickupError(2).ToArray()) }));
            Assert.That(BagCount(session, product.ItemId), Is.Zero);
            Assert.That(session.Currency.Meret, Is.EqualTo(500_000));
            Assert.That(StoredMeret(), Is.EqualTo(500_000));
        });
    }

    [Test]
    public void Pickup_PartialQuantityAndLackCountCode3() {
        CashProduct product = CashTestCatalog.Find(1)!;
        Buy(product.Id, 2);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        Pickup(session, row.Serial, row.SubId, 3, 0);
        Assert.That(CashPackets(test).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(CashPacket.PickupError(3).ToArray()) }));

        Pickup(session, row.Serial, row.SubId, 1, 0);
        List<byte[]> first = CashPackets(test);
        Assert.Multiple(() => {
            Assert.That(first, Has.Count.EqualTo(2));
            Assert.That(ReadInventoryPacket(first[1]).Rows.Single().Quantity, Is.EqualTo(1));
            Assert.That(BagCount(session, product.ItemId), Is.EqualTo(1));
        });

        Pickup(session, row.Serial, row.SubId, 1, 0);
        List<byte[]> second = CashPackets(test);
        Assert.Multiple(() => {
            Assert.That(second, Has.Count.EqualTo(2));
            Assert.That(ReadInventoryPacket(second[1]).Rows, Is.Empty);
            Assert.That(BagCount(session, product.ItemId), Is.EqualTo(2));
        });
    }

    [Test]
    public void Pickup_StoreFailureKeepsRowAndGivesNoItem() {
        CashProduct product = CashTestCatalog.Find(1)!;
        Buy(product.Id);
        WireInventoryRow row = ReadInventoryPacket(CashPackets(test)[2]).Rows.Single();

        test.FailSave = _ => true;
        Pickup(session, row.Serial, row.SubId, 1, 0);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(CashPackets(test).Select(Convert.ToHexString),
                Is.EqualTo(new[] { Convert.ToHexString(CashPacket.PickupError(0).ToArray()) }));
            Assert.That(BagCount(session, product.ItemId), Is.Zero);
        });
        RequestInventory(session, 1);
        Assert.That(ReadInventoryPacket(CashPackets(test).Single()).Rows, Has.Count.EqualTo(1));
    }

    [Test]
    public void Gift_EntersReceiverInventory_AcceptSetsFlag_RefundRefusedCode8_PickupDelivers() {
        var receiver = new TestGameSession(test.Options);
        foreach (int itemId in CashTestCatalog.Products.Select(product => product.ItemId).Distinct()) {
            receiver.Register(TestGameSession.Metadata(itemId, slotMax: 10));
        }
        receiver.Start();
        receiver.TakeSent();

        CashProduct product = CashTestCatalog.Find(19)!;
        Gift(product.Id, 1, receiver.Session.PlayerName, "enjoy");
        Assert.That(CashPackets(test).Select(Convert.ToHexString), Is.EqualTo(new[] {
            Convert.ToHexString(CashPacket.GiftResult(1, receiver.Session.PlayerName).ToArray()),
            Convert.ToHexString(CashPacket.Balance(500_000 - product.SalePrice).ToArray()),
        }));

        RequestInventory(receiver.Session, 1);
        List<byte[]> recvInv = CashPackets(receiver);
        Assert.That(recvInv, Has.Count.EqualTo(1));
        List<WireInventoryRow> rows = ReadInventoryPacket(recvInv[0]).Rows;
        Assert.That(rows, Has.Count.EqualTo(1));
        WireInventoryRow giftRow = rows[0];
        Assert.Multiple(() => {
            Assert.That(giftRow.ProductId, Is.EqualTo(product.Id));
            Assert.That(giftRow.Flags, Is.EqualTo(0));
            Assert.That(giftRow.SenderName, Is.EqualTo(session.PlayerName));
            Assert.That(giftRow.GiftMessage, Is.EqualTo("enjoy"));
        });

        // Refunding a gift returns code 8 (refund_gift).
        Refund(receiver.Session, giftRow.Serial, giftRow.SubId, 1);
        Assert.That(CashPackets(receiver).Select(Convert.ToHexString),
            Is.EqualTo(new[] { Convert.ToHexString(CashPacket.RefundError(8).ToArray()) }));

        // AcceptGift (mode 6) sends no reply and flips Flags to 1 on subsequent inventory requests.
        AcceptGift(receiver.Session, giftRow.Serial, giftRow.SubId);
        Assert.That(CashPackets(receiver), Is.Empty);

        RequestInventory(receiver.Session, 1);
        WireInventoryRow accepted = ReadInventoryPacket(CashPackets(receiver).Single()).Rows.Single();
        Assert.That(accepted.Flags, Is.EqualTo(1));

        // Pickup delivers the gifted item to receiver's bag and removes it from cash inventory.
        Pickup(receiver.Session, giftRow.Serial, giftRow.SubId, 1, 0);
        List<byte[]> picked = CashPackets(receiver);
        Assert.Multiple(() => {
            Assert.That(picked, Has.Count.EqualTo(2));
            Assert.That(ReadInventoryPacket(picked[1]).Rows, Is.Empty);
            Assert.That(BagCount(receiver.Session, product.ItemId), Is.EqualTo(1));
        });
    }

    [Test]
    public void Gift_MessageOverCapRefused() {
        var receiver = new TestGameSession(test.Options);
        receiver.Start();
        receiver.TakeSent();

        Gift(1, 1, receiver.Session.PlayerName, new string('x', CashHandler.MaxGiftMessageLength + 1));

        Assert.Multiple(() => {
            Assert.That(CashPackets(test).Select(Convert.ToHexString),
                Is.EqualTo(new[] { Convert.ToHexString(CashPacket.GiftResult(0, receiver.Session.PlayerName).ToArray()) }));
            Assert.That(session.Currency.Meret, Is.EqualTo(500_000));
        });
    }

    // Shared with CashBuyLimitHistoryTests. Columns: the reader's column names (a FromSql query maps its entity's
    // columns by name before it reads, so an empty result still needs them).
    internal sealed class SqlRecorder(params string[] columns) : DbCommandInterceptor {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
            Commands.Add(command.CommandText);
            return InterceptionResult<int>.SuppressWithResult(0);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) {
            Commands.Add(command.CommandText);
            return InterceptionResult<DbDataReader>.SuppressWithResult(new EmptyReader(columns));
        }
    }

    internal sealed class FakeRelationalConnection : DbConnection {
        private ConnectionState state = ConnectionState.Closed;
        [AllowNull]
        public override string ConnectionString { get; set; } = "Server=localhost;Database=test;";
        public override string Database => "test";
        public override string DataSource => "localhost";
        public override string ServerVersion => "8.0.32";
        public override ConnectionState State => state;
        public override void ChangeDatabase(string databaseName) { }
        public override void Close() => state = ConnectionState.Closed;
        public override void Open() => state = ConnectionState.Open;
        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => new FakeTransaction(this, isolationLevel);
        protected override DbCommand CreateDbCommand() => new FakeCommand { Connection = this };
    }

    private sealed class FakeTransaction(DbConnection conn, IsolationLevel level) : DbTransaction {
        public override IsolationLevel IsolationLevel => level;
        protected override DbConnection DbConnection => conn;
        public override void Commit() { }
        public override void Rollback() { }
    }

    private sealed class FakeCommand : DbCommand {
        private readonly FakeParamCollection parameters = new();
        [AllowNull]
        public override string CommandText { get; set; } = string.Empty;
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; }
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get; set; }
        protected override DbParameterCollection DbParameterCollection => parameters;
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => new FakeParameter();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => new EmptyReader([]);
    }

    private sealed class FakeParameter : DbParameter {
        public override DbType DbType { get; set; }
        public override ParameterDirection Direction { get; set; }
        public override bool IsNullable { get; set; }
        [AllowNull]
        public override string ParameterName { get; set; } = string.Empty;
        public override int Size { get; set; }
        [AllowNull]
        public override string SourceColumn { get; set; } = string.Empty;
        public override bool SourceColumnNullMapping { get; set; }
        public override object? Value { get; set; }
        public override void ResetDbType() { }
    }

    private sealed class FakeParamCollection : DbParameterCollection {
        private readonly List<object> list = [];
        public override int Count => list.Count;
        public override object SyncRoot => list;
        public override int Add(object value) { list.Add(value); return list.Count - 1; }
        public override void AddRange(Array values) { foreach (object v in values) list.Add(v); }
        public override void Clear() => list.Clear();
        public override bool Contains(object value) => list.Contains(value);
        public override bool Contains(string value) => false;
        public override void CopyTo(Array array, int index) => list.CopyTo(array.Cast<object>().ToArray(), index);
        public override System.Collections.IEnumerator GetEnumerator() => list.GetEnumerator();
        public override int IndexOf(object value) => list.IndexOf(value);
        public override int IndexOf(string parameterName) => -1;
        public override void Insert(int index, object value) => list.Insert(index, value);
        public override void Remove(object value) => list.Remove(value);
        public override void RemoveAt(int index) => list.RemoveAt(index);
        public override void RemoveAt(string parameterName) { }
        protected override DbParameter GetParameter(int index) => (DbParameter) list[index];
        protected override DbParameter GetParameter(string parameterName) => throw new IndexOutOfRangeException();
        protected override void SetParameter(int index, DbParameter value) => list[index] = value;
        protected override void SetParameter(string parameterName, DbParameter value) { }
    }

    private sealed class EmptyReader(string[] columns) : DbDataReader {
        public override object this[int ordinal] => throw new IndexOutOfRangeException();
        public override object this[string name] => throw new IndexOutOfRangeException();
        public override int Depth => 0;
        public override int FieldCount => columns.Length;
        public override bool HasRows => false;
        public override bool IsClosed => false;
        public override int RecordsAffected => 0;
        public override bool GetBoolean(int ordinal) => false;
        public override byte GetByte(int ordinal) => 0;
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => 0;
        public override char GetChar(int ordinal) => '\0';
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => 0;
        public override string GetDataTypeName(int ordinal) => string.Empty;
        public override DateTime GetDateTime(int ordinal) => default;
        public override decimal GetDecimal(int ordinal) => 0;
        public override double GetDouble(int ordinal) => 0;
        public override Type GetFieldType(int ordinal) => typeof(object);
        public override float GetFloat(int ordinal) => 0;
        public override Guid GetGuid(int ordinal) => default;
        public override short GetInt16(int ordinal) => 0;
        public override int GetInt32(int ordinal) => 0;
        public override long GetInt64(int ordinal) => 0;
        public override string GetName(int ordinal) => columns[ordinal];
        public override int GetOrdinal(string name) => Array.IndexOf(columns, name);
        public override string GetString(int ordinal) => string.Empty;
        public override object GetValue(int ordinal) => DBNull.Value;
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
        public override bool Read() => false;
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
    }
}
