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
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The market's searches. The items and listings are made up.
public class MeretMarketSearchTests {
    private const int FirstItem = 11390100, Kinds = 12;
    private const int Tab = 50, SubTab = 51;

    private TestGameSession test = null!;
    private GameSession session => test.Session;

    [SetUp]
    public void SetUp() {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        test = new TestGameSession(options);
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

    // One row the client could not be shown (no look, an item that is gone) is left out of every list.
    [Test]
    public void ARowWithoutALook_IsLeftOut([Values((byte) 27, (byte) 28, (byte) 102, (byte) 104, (byte) 105)] byte mode) {
        List(0, 1);
        long noLook = List(0, 1).Id, noItem = List(0, 1).Id;
        using (var context = new Ms2Context(test.Options)) {
            var row = context.UgcMarketItem.Single(entry => entry.Id == noLook);
            row.Look = null!;
            context.UgcMarketItem.Single(entry => entry.Id == noItem).ItemId = 1;
            context.SaveChanges();
        }

        byte[] answer = Send(mode).Single();
        // 0x66 counts the promoted and the new designs in one number.
        Assert.That(BitConverter.ToInt32(answer, 3), Is.EqualTo(1));
    }
}
