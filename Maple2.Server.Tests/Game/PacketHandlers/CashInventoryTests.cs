using System;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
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
    private const byte ModeInventory = 5;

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

    private sealed class SqlRecorder : DbCommandInterceptor {
        public List<string> Commands { get; } = [];

        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result) {
            Commands.Add(command.CommandText);
            return InterceptionResult<int>.SuppressWithResult(0);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result) {
            Commands.Add(command.CommandText);
            return InterceptionResult<DbDataReader>.SuppressWithResult(new EmptyReader());
        }
    }

    private sealed class FakeRelationalConnection : DbConnection {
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
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => new EmptyReader();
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

    private sealed class EmptyReader : DbDataReader {
        public override object this[int ordinal] => throw new IndexOutOfRangeException();
        public override object this[string name] => throw new IndexOutOfRangeException();
        public override int Depth => 0;
        public override int FieldCount => 0;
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
        public override string GetName(int ordinal) => string.Empty;
        public override int GetOrdinal(string name) => -1;
        public override string GetString(int ordinal) => string.Empty;
        public override object GetValue(int ordinal) => DBNull.Value;
        public override int GetValues(object[] values) => 0;
        public override bool IsDBNull(int ordinal) => true;
        public override bool NextResult() => false;
        public override bool Read() => false;
        public override System.Collections.IEnumerator GetEnumerator() => Array.Empty<object>().GetEnumerator();
    }
}
