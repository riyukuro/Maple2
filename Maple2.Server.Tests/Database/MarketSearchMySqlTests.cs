using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools.Extensions;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Tests.Game;
using Microsoft.EntityFrameworkCore;
using UgcMarketRow = Maple2.Database.Model.UgcMarketItem;

namespace Maple2.Server.Tests.Database;

// Searches of a design market with many listings on MySQL, sent as the client sends them. Each prints its time and
// the memory it took, and its page must hold the listings a plain read of the table gives.
// Runs only when MS2_TEST_GAME_DB holds the connection string of a scratch MySQL game database. The listings are made up.
public class MarketSearchMySqlTests {
    private static readonly string? Connection = Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
    private const int FirstItem = 11390000, Kinds = 20, Total = 50_000;
    private const byte Designs = 3;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private DbContextOptions options = null!;

    private sealed record Listing(long Id, int ItemId, long Price, int Sales, DateTime Created, string Name, string Description, string[] Tags);
    private static List<Listing> listed = [];

    [OneTimeSetUp]
    public void Fill() {
        if (Connection == null) {
            Assert.Ignore("the time of a market search needs a real database: set MS2_TEST_GAME_DB");
        }
        options = new DbContextOptionsBuilder().UseMySql(Connection, ServerVersion.AutoDetect(Connection)).Options;
        Clear();
        string[] words = ["Cat", "dog", "\uACE0\uC591\uC774", "\u00C9clair", "50%_off", "back\\slash", "\"quoted\""];
        var random = new Random(7);
        DateTime start = DateTime.Now.AddDays(-5);
        start = start.AddTicks(-(start.Ticks % TimeSpan.TicksPerSecond));
        using var context = new Ms2Context(options);
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        var rows = new List<UgcMarketRow>();
        for (int i = 0; i < Total; i++) {
            rows.Add(new UgcMarketRow {
                ItemId = FirstItem + random.Next(Kinds),
                Price = 100 * random.Next(1, 200),
                SalesCount = random.Next(50),
                TabId = 1,
                Status = UgcMarketListingStatus.Active,
                ListingEndTime = DateTime.Now.AddDays(i % 10 == 0 ? -1 : 3),
                PromotionEndTime = DateTime.UnixEpoch,
                AccountId = 1,
                CharacterId = 1,
                CharacterName = "Seller",
                Description = i % 50 == 0 ? $"with {words[random.Next(words.Length)]}" : "a plain design",
                Tags = [$"tag{i % 97}", words[i % 500 % words.Length] + i % 11],
                Look = new Maple2.Database.Model.UgcItemLook(0, "", $"Design {words[random.Next(words.Length)]} {i}", 1, 1, "Seller", 0, "item/ugc/design.png"),
                Blueprint = new Maple2.Database.Model.ItemBlueprint(0, 0, 0, 0, DateTimeOffset.UnixEpoch, 0, 0, 0, ""),
                CreationTime = start.AddSeconds(random.Next(100_000)),
            });
            if (rows.Count == 1000 || i == Total - 1) {
                context.UgcMarketItem.AddRange(rows);
                context.SaveChanges();
                context.ChangeTracker.Clear();
                rows.Clear();
            }
        }
        listed = context.UgcMarketItem.AsNoTracking().Where(row => row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds && row.ListingEndTime > DateTime.Now)
            .OrderBy(row => row.Id).AsEnumerable()
            .Select(row => new Listing(row.Id, row.ItemId, row.Price, row.SalesCount, row.CreationTime, row.Look.Name, row.Description, row.Tags)).ToList();
    }

    [OneTimeTearDown]
    public void Clear() {
        if (Connection != null) {
            using var context = new Ms2Context(options);
            context.UgcMarketItem.Where(row => row.ItemId >= FirstItem && row.ItemId < FirstItem + Kinds).ExecuteDelete();
        }
    }

    [SetUp]
    public void SetUp() {
        test = new TestGameSession(options);
        test.Register(Enumerable.Range(FirstItem, Kinds).Select(id => Item(id)).ToArray());
        test.Start();
        test.EnterMap(TestGameSession.Map(90000100));
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(new MeretMarketTable(new Dictionary<int, MeretMarketItemMetadata>()), _ => null));
        test.TakeSent();
    }

    // Every other item is a woman's.
    private static ItemMetadata Item(int id) {
        ItemMetadata item = TestGameSession.Metadata(id, EquipSlot.CP, slotMax: 1);
        return item with { Limit = item.Limit with { Gender = id % 2 == 0 ? Gender.All : Gender.Female } };
    }

    private MeretMarketHandler Handler() =>
        new() { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = null! };

    private static void Condition(ByteWriter writer, MeretMarketSort sort, int startPage, string text, byte gender) {
        writer.WriteInt(1);
        writer.WriteByte(gender);
        writer.WriteInt(0xfff);
        writer.Write<MeretMarketSort>(sort);
        writer.WriteUnicodeString(text);
        writer.WriteInt(startPage);
        writer.WriteInt(startPage);
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteByte(0x12);
    }

    private long[] PageIds(MeretMarketSort sort, int startPage, string text, byte gender) {
        var search = TestGameSession.Packet(writer => Condition(writer, sort, startPage, text, gender)).ReadClass<MeretMarketSearch>();
        return Handler().SearchPage(session, search, MeretMarketSection.Ugc).Entries.Cast<UgcMarketItem>().Select(entry => entry.Id).ToArray();
    }

    private (int Count, int Total, long First, double Ms, double Mb) Search(MeretMarketSort sort, int startPage, string text, byte gender) {
        ByteReader request = TestGameSession.Packet(writer => {
            writer.WriteByte(104);
            Condition(writer, sort, startPage, text, gender);
            writer.WriteByte(Designs);
        });
        MeretMarketHandler handler = Handler();
        long bytes = GC.GetTotalAllocatedBytes(true), start = Stopwatch.GetTimestamp();
        handler.Handle(session, request);
        double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds, mb = (GC.GetTotalAllocatedBytes(true) - bytes) / 1048576.0;
        byte[] answer = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.MeretMarket);
        int count = BitConverter.ToInt32(answer, 3);
        // After the page: a true byte, the kind byte, an int and the listing's id.
        return (count, BitConverter.ToInt32(answer, 7), count == 0 ? 0 : BitConverter.ToInt64(answer, 21), ms, mb);
    }

    [TestCase(MeretMarketSort.MostRecent, 1, "", (byte) 3)]
    [TestCase(MeretMarketSort.PriceLowest, 1, "", (byte) 3)]
    [TestCase(MeretMarketSort.PriceHighest, 401, "", (byte) 3)]
    [TestCase(MeretMarketSort.TopSeller, 1, "", (byte) 1)]
    [TestCase(MeretMarketSort.None, 2496, "", (byte) 3)]
    [TestCase(MeretMarketSort.MostRecent, 1, "cAT", (byte) 3)]
    [TestCase(MeretMarketSort.MostRecent, 1, "\uACE0\uC591", (byte) 3)]
    [TestCase(MeretMarketSort.PriceLowest, 1, "\u00e9CL", (byte) 3)]
    [TestCase(MeretMarketSort.PriceLowest, 1, "ecl", (byte) 3)]
    [TestCase(MeretMarketSort.PriceLowest, 6, "0%_O", (byte) 3)]
    [TestCase(MeretMarketSort.PriceLowest, 1, "K\\S", (byte) 1)]
    [TestCase(MeretMarketSort.PriceLowest, 1, "\"QUOTED\"", (byte) 3)]
    [TestCase(MeretMarketSort.PriceLowest, 1, "no such design", (byte) 3)]
    public void Search_AnswersTheSamePage(MeretMarketSort sort, int startPage, string text, byte gender) {
        IEnumerable<Listing> expected = listed.Where(row => gender == 3 || row.ItemId % 2 == 0 || gender == 2);
        if (text.Length > 0) {
            expected = expected.Where(row => new[] { row.Name, row.Description }.Concat(row.Tags).Any(part => part.Contains(text, StringComparison.OrdinalIgnoreCase)));
        }
        List<Listing> all = (sort switch {
            MeretMarketSort.MostRecent => expected.OrderByDescending(row => row.Created),
            MeretMarketSort.PriceLowest => expected.OrderBy(row => row.Price),
            MeretMarketSort.PriceHighest => expected.OrderByDescending(row => row.Price),
            MeretMarketSort.TopSeller => expected.OrderByDescending(row => row.Sales),
            _ => expected,
        }).ToList();
        List<Listing> page = all.Skip((startPage - 1) * 0x12).Take(5 * 0x12).ToList();

        Search(sort, startPage, text, gender);
        (int count, int total, long first, double ms, double mb) = Search(sort, startPage, text, gender);
        TestContext.Out.WriteLine($"MARKET {sort} page {startPage} '{text}' of {total}: {ms:F1} ms, {mb:F1} MB");
        Assert.That((count, total, first), Is.EqualTo((page.Count, all.Count, page.FirstOrDefault()?.Id ?? 0)));
        Assert.That(PageIds(sort, startPage, text, gender), Is.EqualTo(page.Select(row => row.Id)));
    }
}
