using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Database.Context;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The market's searches: a page read from the database holds what sorting every listing and cutting the page gives,
// and a character's searches have a rate limit. The items and listings are made up.
public class MeretMarketSearchTests {
    protected const int FirstItem = 11390100, Kinds = 12;
    private const int Tab = 50, SubTab = 51;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    protected virtual DbContextOptions Options() => new DbContextOptionsBuilder()
        .UseInMemoryDatabase(Guid.NewGuid().ToString())
        .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
        .Options;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession(Options());
        test.Register(Enumerable.Range(0, Kinds).Select(Item).ToArray());
        test.Start();
        test.EnterMap(TestGameSession.Map(90000100));
        SetPremium();
        test.TakeSent();
    }

    private static readonly JobCode[][] Jobs = [[], [JobCode.Knight], [JobCode.Berserker], [JobCode.Knight, JobCode.Berserker]];

    private static ItemMetadata Item(int kind) {
        ItemMetadata item = TestGameSession.Metadata(FirstItem + kind, EquipSlot.CP, slotMax: 1);
        JobCode[] jobs = Jobs[kind % Jobs.Length];
        return item with {
            Name = $"Product {kind % 5}",
            Limit = item.Limit with { Gender = (Gender) (kind % 3), JobLimits = jobs, JobRecommends = jobs },
        };
    }

    private void SetTab(bool sortGender, bool sortJob) {
        var tabs = new Dictionary<int, MeretMarketCategoryTable.Tab> { [Tab] = new([], sortGender, sortJob, [SubTab]) };
        test.SetTable(new MeretMarketCategoryTable(new Dictionary<int, IReadOnlyDictionary<int, MeretMarketCategoryTable.Tab>> {
            [(int) MeretMarketSection.Ugc] = tabs,
            [(int) MeretMarketSection.Premium] = tabs,
        }));
    }

    private void SetPremium(params MeretMarketItemMetadata[] rows) {
        object server = typeof(GameSession).GetField("server", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        typeof(Maple2.Server.Game.GameServer).GetField("premiumMarketCache", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(server, Maple2.Server.Game.GameServer.PremiumMarket(new MeretMarketTable(rows.ToDictionary(row => row.Id)),
                id => session.ItemMetadata.TryGet(id, out ItemMetadata? item) ? item : null));
    }

    private static MeretMarketItemMetadata Premium(int id, int kind, int tab, long price) =>
        new(id, 0, tab, string.Empty, MeretMarketBannerTag.None, FirstItem + kind, 1, 1, 0, 0, MeretMarketItemSaleTag.None, MeretMarketCurrencyType.Meret,
            price, 0, 0, 0, JobFilterFlag.None, false, 0, 0, 0, 0, false, false, false, string.Empty, 0, 0);

    private UgcMarketItem List(int kind, int tab, long price = 100, int sales = 0, string name = "Design", bool ended = false) {
        session.ItemMetadata.TryGet(FirstItem + kind, out ItemMetadata? metadata);
        using GameStorage.Request db = test.Storage.Context();
        return db.CreateUgcMarketItem(new UgcMarketItem(metadata!) {
            Price = price,
            SalesCount = sales,
            TabId = tab,
            Status = UgcMarketListingStatus.Active,
            ListingEndTime = DateTime.Now.AddDays(ended ? -1 : 1).ToEpochSeconds(),
            PromotionEndTime = 0,
            SellerAccountId = 1,
            SellerCharacterId = 1,
            SellerCharacterName = "Seller",
            Description = string.Empty,
            Tags = [],
            Look = new UgcItemLook { Name = name, Url = "item/ugc/design.png" },
            Blueprint = new ItemBlueprint(),
        })!;
    }

    private MeretMarketHandler Handler() =>
        new() { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata, BanWordStorage = null! };

    private static long Id(MarketItem item) => item is UgcMarketItem design ? design.Id : ((PremiumMarketItem) item).Id;

    // CMeratMarketSchCond::Write.
    private static void Condition(ByteWriter writer, int tab, byte gender, int job, MeretMarketSort sort, string text, int startPage, byte perPage) {
        writer.WriteInt(tab);
        writer.WriteByte(gender);
        writer.WriteInt(job);
        writer.Write<MeretMarketSort>(sort);
        writer.WriteUnicodeString(text);
        writer.WriteInt(startPage);
        writer.WriteInt(startPage);
        writer.WriteByte(0);
        writer.WriteByte(0);
        writer.WriteByte(perPage);
    }

    private List<byte[]> Send(byte mode, int tab = 1) {
        Handler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(mode);
            if (mode == 102) {
                return;
            }
            Condition(writer, tab, 3, 0xfff, MeretMarketSort.PriceLowest, mode == 105 ? "Design" : "", 1, 0x12);
            if (mode == 104) {
                writer.WriteByte((byte) 3); // the design section
            } else if (mode == 105) {
                writer.WriteBool(true);
            }
        }));
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.MeretMarket).ToList();
    }

    // The order is the sort's, then by job, by gender (where the tab sorts by them), a design before a product, by id.
    [Test]
    public void Page_IsTheOneOfTheWholeSortedList([Values] bool sortGender, [Values] bool sortJob) {
        SetTab(sortGender, sortJob);
        var random = new Random(3);
        for (int i = 0; i < 90; i++) {
            List(random.Next(Kinds), random.Next(2) == 0 ? Tab : SubTab + random.Next(2), random.Next(1, 6), random.Next(4), random.Next(3) == 0 ? "Red one" : "Blue", random.Next(8) == 0);
        }
        SetPremium(Enumerable.Range(0, 25).Select(i => Premium(900000 + i, random.Next(Kinds), random.Next(3) == 0 ? SubTab : Tab, random.Next(1, 6))).ToArray());

        List<MarketItem> listings;
        using (GameStorage.Request db = test.Storage.Context())
        using (var context = new Ms2Context(test.Options)) {
            long[] running = context.UgcMarketItem.Where(row => row.ListingEndTime > DateTime.Now).OrderBy(row => row.Id).Select(row => row.Id).ToArray();
            listings = running.Select(id => (MarketItem) db.GetUgcMarketItem(id)!).ToList();
        }
        listings.AddRange(session.GetPremiumMarketItems(Tab, SubTab));

        MeretMarketHandler handler = Handler();
        for (int i = 0; i < 400; i++) {
            var section = (MeretMarketSection) new[] { (int) MeretMarketSection.All, (int) MeretMarketSection.Premium, (int) MeretMarketSection.Ugc }[random.Next(3)];
            int tab = random.Next(3) == 0 ? 1 : Tab;
            byte gender = (byte) random.Next(1, 4);
            int job = random.Next(3) == 0 ? (int) JobCode.Knight.FilterFlag() : 0xfff;
            var sort = (MeretMarketSort) random.Next(0, 7);
            string text = new[] { "", "", "rED", "Product 1", "none" }[random.Next(5)];
            int startPage = random.Next(0, 9);
            byte perPage = (byte) random.Next(0, 5);

            IEnumerable<MarketItem> found = listings.Where(item => section == MeretMarketSection.All || item is UgcMarketItem == (section == MeretMarketSection.Ugc));
            if (tab != 1) {
                found = found.Where(item => item.TabId is Tab or SubTab);
            }
            if (text.Length > 0) {
                found = MeretMarketHandler.FilterByString(found, text, session.TableMetadata.ItemNameTable);
            }
            found = found.Where(item => MeretMarketHandler.IsFor(item.ItemMetadata, (GenderFilterFlag) gender, (JobFilterFlag) job));
            long[] all = MeretMarketHandler.Sort(found, sort, tab != 1 && sortJob, tab != 1 && sortGender).Select(Id).ToArray();
            (int skip, int take) = MeretMarketHandler.PageRange(startPage, perPage);

            var search = TestGameSession.Packet(writer => Condition(writer, tab, gender, job, sort, text, startPage, perPage)).ReadClass<MeretMarketSearch>();
            (ICollection<MarketItem> entries, int total) = handler.SearchPage(session, search, section);
            string asked = $"{section} tab {tab} gender {gender} job {job:x} {sort} '{text}' page {startPage} of {perPage}";
            Assert.That(total, Is.EqualTo(all.Length), asked);
            Assert.That(entries.Select(Id), Is.EqualTo(all.Skip(skip).Take(take)), asked);
        }
    }

    // The client sends the typed words as they are and shows a product by its own table's name, so a product is found by
    // that name as well as by the metadata's, in any case, with or without its spaces.
    [TestCase("\ube68\uac04 \ubc30\uc9c0", 1)] // the Korean name
    [TestCase("\ubc30\uc9c0", 2)]
    [TestCase("\ube68\uac04\ubc30\uc9c0", 1)]
    [TestCase("ROTES", 1)]
    [TestCase("product1", 1)]
    [TestCase("Product 1", 1)]
    [TestCase("1 product", 0)]
    public void AProductIsFoundByItsNameInEveryLanguage(string typed, int count) {
        SetTab(false, false);
        SetPremium(Premium(1, 1, Tab, 100), Premium(2, 2, Tab, 100));
        test.SetTable(new ItemNameTable(new Dictionary<int, string[]> {
            [FirstItem + 1] = ["\ube68\uac04 \ubc30\uc9c0", "Rotes Abzeichen"],
            [FirstItem + 2] = ["\ubc30\uc9c0"],
        }));

        var search = TestGameSession.Packet(writer => Condition(writer, Tab, (byte) GenderFilterFlag.All, 0xFFFFFFF, MeretMarketSort.None, typed, 1, 18)).ReadClass<MeretMarketSearch>();
        (ICollection<MarketItem> entries, int total) = Handler().SearchPage(session, search, MeretMarketSection.Premium);

        Assert.That((entries.Count, total), Is.EqualTo((count, count)));
    }

    // A tab that sorts by job, with items of different jobs.
    [Test]
    public void ATabSortedByJob_AnswersThePage() {
        SetTab(false, true);
        List(2, Tab); // Berserker
        List(1, Tab); // Knight
        List(0, Tab); // every job

        byte[] answer = Send(104, Tab).Single();
        Assert.That(BitConverter.ToInt32(answer, 3), Is.EqualTo(3));
    }

    protected virtual void RemoveLook(Ms2Context context, long id) {
        context.UgcMarketItem.Single(entry => entry.Id == id).Look = null!;
        context.SaveChanges();
    }

    // One row the client could not be shown (no look, an item that is gone) is left out of every list.
    [Test]
    public void ARowWithoutALook_IsLeftOut([Values((byte) 27, (byte) 28, (byte) 102, (byte) 104, (byte) 105)] byte mode) {
        List(0, 1);
        long noLook = List(0, 1).Id, noItem = List(0, 1).Id;
        using (var context = new Ms2Context(test.Options)) {
            RemoveLook(context, noLook);
            context.UgcMarketItem.Single(entry => entry.Id == noItem).ItemId = 1;
            context.SaveChanges();
        }

        byte[] answer = Send(mode).Single();
        // 0x66 counts the promoted and the new designs in one number.
        Assert.That(BitConverter.ToInt32(answer, 3), Is.EqualTo(1));
    }

    // Past the burst a search is answered with an empty page, without a search; one more comes back in with time. The
    // requests share one bucket.
    [Test]
    public void SearchesPastTheBurst_GetAnEmptyPage([Values((byte) 27, (byte) 28, (byte) 102, (byte) 104, (byte) 105)] byte mode) {
        List(0, 1);
        for (int i = 0; i < AbuseLimitSetting.DefaultMarketSearchBurst; i++) {
            Assert.That(BitConverter.ToInt32(Send(mode).Single(), 3), Is.EqualTo(1), $"search {i}");
        }
        // The searches above took some time, in which a few more came back in.
        int more = 0;
        while (BitConverter.ToInt32(Send(mode).Single(), 3) == 1) {
            Assert.That(++more, Is.LessThan(30));
        }

        long now = Environment.TickCount64;
        Assert.That(CharacterLimits.RefuseMarketSearch(session, now + AbuseLimitSetting.DefaultMarketSearchRefillMs), Is.False, "one more after the refill");
        session.Player.Value.Account.AdminPermissions = AdminPermissions.GameMaster;
        for (int i = 0; i < 50; i++) {
            Assert.That(CharacterLimits.RefuseMarketSearch(session, now), Is.False, "a GM is not limited");
        }
    }
}
