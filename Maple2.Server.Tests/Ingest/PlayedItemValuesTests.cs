using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

public class PlayedItemValuesTests {
    private static ItemMetadata Item(long[] sell, long[] customSell, TransferType transfer = TransferType.Tradable, bool enableBreak = false, int gearScore = 0,
            int repack = 0, int repackConsume = 0, int socket = 0, int level = 1, string category = "", Gender gender = Gender.All,
            JobCode[]? jobs = null, JobCode[]? recommends = null, JobCode[]? disabled = null, int tradableCount = 0, bool shopSell = true, int slotMax = 1,
            bool remakeDisable = false) {
        var limit = new ItemMetadataLimit(gender, level, transfer, 4, shopSell, enableBreak, true, false, false, false, false, 0, jobs ?? [], recommends ?? [],
            DisableJobLimits: disabled);
        var property = new ItemMetadataProperty(false, 0, slotMax, 1, 0, category, string.Empty, ItemTag.None, 0, 0, gearScore, 0, 0, tradableCount, 0, repack, repackConsume, [],
            false, socket, false, [], sell, customSell, 0, 0) { RemakeDisable = remakeDisable };
        return new ItemMetadata(13100034, "Item", [], "", [], new ItemMetadataLife(0, 0), property, new ItemMetadataCustomize(0, 0), limit, null, null, [], null, null,
            null, null);
    }

    // 13100034: the pack's older row (untradeable, a price per rarity with a custom first price), the client's
    // (bound on trade, one price at every rarity, gear score 42): every value the
    // client reads is its own, the server-only ones (trade count) stay the pack's, and the custom price is gone.
    [Test]
    public void Take_TheClientsValues() {
        ItemMetadata pack = Item([3110, 3888, 4976, 6220, 7620, 9175], [3110, 0, 0, 0, 0, 0], TransferType.Untradeable, gearScore: 40, repack: 0, socket: 0,
            level: 38, category: "Sword", recommends: [JobCode.Knight, JobCode.Thief], tradableCount: 2);
        ItemMetadata client = Item([6220, 6220, 6220, 6220, 6220, 6220], [], TransferType.BindOnTrade, enableBreak: true, gearScore: 42, repack: 3, repackConsume: 75,
            socket: 7, level: 40, category: "OH", gender: Gender.Female, jobs: [JobCode.Thief], recommends: [JobCode.Thief], disabled: [JobCode.Knight],
            shopSell: false, slotMax: 99, remakeDisable: true);
        var counts = new PlayedItemValues.Counts();
        ItemMetadata taken = PlayedItemValues.Take(pack, client, counts);
        Assert.Multiple(() => {
            Assert.That(taken.Property.SellPrices, Is.EqualTo(client.Property.SellPrices));
            Assert.That(taken.Property.CustomSellPrices, Is.Empty);
            Assert.That(PlayedItemValues.ListPrice(taken, 1), Is.EqualTo(6220));
            Assert.That((taken.Limit.TransferType, taken.Limit.EnableBreak, taken.Limit.Level, taken.Limit.Gender),
                Is.EqualTo((TransferType.BindOnTrade, true, 40, Gender.Female)));
            Assert.That((taken.Property.GearScore, taken.Property.RepackCount, taken.Property.RepackConsumeCount, taken.Property.SocketId, taken.Property.Category),
                Is.EqualTo((42, 3, 75, 7, "OH")));
            Assert.That(taken.Limit.JobLimits, Is.EqualTo(new[] { JobCode.Thief }));
            Assert.That(taken.Limit.JobRecommends, Is.EqualTo(new[] { JobCode.Thief }));
            Assert.That(taken.Limit.DisableJobLimits, Is.EqualTo(new[] { JobCode.Knight }));
            Assert.That((taken.Limit.ShopSell, taken.Property.SlotMax, taken.Property.RemakeDisable), Is.EqualTo((false, 99, true)));
            Assert.That(taken.Property.TradableCount, Is.EqualTo(2));
            Assert.That((counts.Items, counts.SellPrices, counts.CustomSellPricesCleared, counts.EffectiveSellPrices, counts.TransferType, counts.EnableBreak),
                Is.EqualTo((1, 1, 1, 1, 1, 1)));
            Assert.That((counts.GearScore, counts.RepackCount, counts.RepackConsumeCount, counts.SocketId, counts.Level, counts.Category, counts.Gender),
                Is.EqualTo((1, 1, 1, 1, 1, 1, 1)));
            Assert.That((counts.JobLimits, counts.DisableJobLimits, counts.JobRecommends, counts.ShopSell, counts.SlotMax, counts.RemakeDisable),
                Is.EqualTo((1, 1, 1, 1, 1, 1)));
        });
    }

    // A client row with the pack's values leaves the row as it is (no count), also when the lists are other arrays; a
    // custom list of zeros (no custom price) stays.
    [Test]
    public void Take_SameValuesStay() {
        ItemMetadata pack = Item([10, 20, 30, 40, 50, 60], [0, 0, 0, 0, 0, 0], recommends: [JobCode.Archer]);
        ItemMetadata client = Item([10, 20, 30, 40, 50, 60], [], recommends: [JobCode.Archer]);
        var counts = new PlayedItemValues.Counts();
        Assert.That(PlayedItemValues.Take(pack, client, counts), Is.SameAs(pack));
        Assert.That((counts.Items, counts.SellPrices, counts.CustomSellPricesCleared, counts.EffectiveSellPrices, counts.JobRecommends), Is.EqualTo((1, 0, 0, 0, 0)));
        // The pack's six zeros are the client's missing price; its "0" (every job) is the client's missing recommendJobs.
        ItemMetadata zeros = Item([0, 0, 0, 0, 0, 0], [], recommends: [JobCode.None]);
        Assert.That(PlayedItemValues.Take(zeros, Item([], [], recommends: []), counts), Is.SameAs(zeros));
    }

    // 30000145: the pack recommends it to four jobs, the client to none: it is for every job, written as the pack
    // writes that ([None]).
    [Test]
    public void Take_NoClientRecommendation_EveryJob() {
        ItemMetadata pack = Item([], [], recommends: [JobCode.Newbie, JobCode.Knight, JobCode.Berserker, JobCode.RuneBlader]);
        var counts = new PlayedItemValues.Counts();
        Assert.That(PlayedItemValues.Take(pack, Item([], [], recommends: []), counts).Limit.JobRecommends, Is.EqualTo(new[] { JobCode.None }));
        Assert.That(counts.JobRecommends, Is.EqualTo(1));
    }

    // The pack's custom price was the one the server sold at; the client's list has that price, so the sale price
    // stays while the list and the custom price change.
    [Test]
    public void Take_CustomPriceTheClientLists_SamePrice() {
        ItemMetadata pack = Item([0, 0, 0, 0, 0, 0], [0, 0, 0, 0, 20000, 0]);
        ItemMetadata client = Item([20000, 20000, 20000, 20000, 20000, 20000], []);
        var counts = new PlayedItemValues.Counts();
        ItemMetadata taken = PlayedItemValues.Take(pack, client, counts);
        Assert.That(PlayedItemValues.ListPrice(taken, 5), Is.EqualTo(PlayedItemValues.ListPrice(pack, 5)));
        Assert.That((counts.SellPrices, counts.CustomSellPricesCleared, counts.EffectiveSellPrices), Is.EqualTo((1, 1, 1)));
    }

    // A pack row of BlackMarketOnly (31000163) or BindPet (61000168) keeps its type: the client's rule gives 6 and 7 no
    // meaning (CItemTransfer::ComputeRule 0), the server lists 6 on the black market and binds 7 at a pet summon.
    [TestCase(TransferType.BlackMarketOnly, TransferType.Tradable)]
    [TestCase(TransferType.BindPet, TransferType.BindOnEquip)]
    public void Take_BlackMarketAndPetTypesStay(TransferType packType, TransferType clientType) {
        var counts = new PlayedItemValues.Counts();
        ItemMetadata taken = PlayedItemValues.Take(Item([10], [], packType), Item([10], [], clientType), counts);
        Assert.That((taken.Limit.TransferType, counts.TransferType, counts.TransferTypeKept), Is.EqualTo((packType, 0, 1)));
    }
}
