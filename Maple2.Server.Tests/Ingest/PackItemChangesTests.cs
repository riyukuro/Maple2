using System.Collections.Generic;
using System.IO;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// What a server pack changes of an item in the data folder goes before the played client's values; all else stays that client's.
public class PackItemChangesTests {
    private string root = null!;

    [SetUp]
    public void SetUp() => root = Directory.CreateTempSubdirectory("ms2-pack-items-test-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(root, true);

    private static ItemMetadata Item(long[] sell, long[]? custom = null, int level = 1, TransferType transfer = TransferType.Tradable, int slotMax = 1,
            bool shopSell = true, JobCode[]? jobs = null, JobCode[]? recommends = null, JobCode[]? disabled = null) {
        var limit = new ItemMetadataLimit(Gender.All, level, transfer, 4, shopSell, false, true, false, false, false, false, 0, jobs ?? [], recommends ?? [],
            DisableJobLimits: disabled);
        var property = new ItemMetadataProperty(false, 0, slotMax, 1, 0, "", string.Empty, ItemTag.None, 0, 0, 0, 0, 0, 0, 0, 0, 0, [],
            false, 0, false, [], sell, custom ?? [], 0, 0);
        return new ItemMetadata(13100034, "Item", [], "", [], new ItemMetadataLife(0, 0), property, new ItemMetadataCustomize(0, 0), limit, null, null, [], null, null,
            null, null);
    }

    [Test]
    public void Keep_OnlyWhatThePackChanged() {
        ItemMetadata taken = Item([500, 500], [], 40, TransferType.BindOnTrade, 99, false, [JobCode.Thief], [JobCode.Thief]);
        ItemMetadata stock = Item([100, 100], [90], 38, TransferType.Untradeable, 10, true, [JobCode.Knight], [JobCode.Knight]);
        ItemMetadata kept = PackItemChanges.Keep(taken, stock, stock with {
            Property = stock.Property with { SellPrices = [7, 7] },
            Limit = stock.Limit with { Level = 1, JobLimits = [JobCode.Archer] },
        });
        Assert.That(kept.Property.SellPrices, Is.EqualTo(new long[] { 7, 7 }));
        Assert.That(PlayedItemValues.ListPrice(kept, 1), Is.EqualTo(7), "the game's own custom price may not hide the changed price");
        Assert.That(kept.Limit.JobLimits, Is.EqualTo(new[] { JobCode.Archer }));
        Assert.That(kept.Limit.JobRecommends, Is.EqualTo(new[] { JobCode.Thief }));
        Assert.That((kept.Limit.Level, kept.Limit.TransferType, kept.Limit.ShopSell, kept.Property.SlotMax), Is.EqualTo((1, TransferType.BindOnTrade, false, 99)));
    }

    [Test]
    public void Keep_AChangedCustomPrice_AndNoRecommendedJob() {
        ItemMetadata taken = Item([500, 500], recommends: [JobCode.Thief]);
        ItemMetadata kept = PackItemChanges.Keep(taken, Item([100], [90], recommends: [JobCode.Knight]), Item([100], [80], recommends: []));
        Assert.That(PlayedItemValues.ListPrice(kept, 1), Is.EqualTo(80));
        Assert.That(PlayedItemValues.ListPrice(kept, 2), Is.EqualTo(500));
        Assert.That(kept.Limit.JobRecommends, Is.EqualTo(new[] { JobCode.None }));
    }

    // The same values in other lists, and prices left out instead of 0, are no change: the row stays the very same.
    [Test]
    public void Keep_NothingChanged_IsTheSameRow() {
        ItemMetadata taken = Item([500, 500], jobs: [JobCode.Thief]);
        Assert.That(PackItemChanges.Keep(taken, Item([100], [0, 0], jobs: [JobCode.Knight]), Item([100, 0], [], jobs: [JobCode.Knight], disabled: [])), Is.SameAs(taken));
    }

    [Test]
    public void Read_TheChangedAndTheNewFiles() {
        string stock = Pack("stock", ("item/1/00/10000001.xml", Row(10)), ("item/1/00/10000002.xml", Row(20)), ("item/1/00/10000003.xml", Row(30)));
        string changed = Pack("changed", ("item/1/00/10000001.xml", Row(10)), ("item/1/00/10000002.xml", Row(21)), ("item/1/00/10000004.xml", Row(40)));
        var problems = new List<string>();
        PackItemChanges? changes = PackItemChanges.Read(changed, name => name == UnchangedPack.DataOption ? Path.GetDirectoryName(stock) : null, problems);
        Assert.That(problems, Is.Empty);
        Assert.That(changes!.Count, Is.EqualTo(2));
        Assert.That(changes.Of(10000001), Is.Null);
        Assert.That((changes.Of(10000002)!.Stock!.InnerXml, changes.Of(10000002)!.Now.InnerXml), Is.EqualTo((Inner(20), Inner(21))));
        Assert.That(changes.Of(10000004)!.Stock, Is.Null);
        Assert.That(PackItemChanges.Read(stock, name => name == UnchangedPack.DataOption ? Path.GetDirectoryName(stock) : null, problems), Is.Null);
        Assert.That(PackItemChanges.Read(changed, _ => null, problems), Is.Null, "nothing says that it is not the game's own");
    }

    [Test]
    public void Read_AFileThatIsNoXml_IsAProblem() {
        string stock = Pack("stock", ("item/1/00/10000001.xml", Row(10)));
        string changed = Pack("changed", ("item/1/00/10000001.xml", "<ms2><environment>"));
        var problems = new List<string>();
        PackItemChanges.Read(changed, name => name == UnchangedPack.DataOption ? Path.GetDirectoryName(stock) : null, problems);
        Assert.That(problems, Has.Count.EqualTo(1));
        Assert.That(problems[0], Does.StartWith("item/1/00/10000001.xml: no XML"));
    }

    private static string Inner(int price) => $"<environment><property><sell price=\"{price}\" /></property></environment>";
    private static string Row(int price) => $"<ms2>{Inner(price)}</ms2>";

    private string Pack(string folder, params (string Name, string Text)[] files) {
        string dir = Path.Combine(root, folder), loose = Path.Combine(root, folder + "-files");
        Directory.CreateDirectory(dir);
        var all = new Dictionary<string, string>();
        foreach ((string name, string text) in files) {
            string path = Path.Combine(loose, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
            all[name] = path;
        }
        string pack = Path.Combine(dir, "Xml.m2d");
        PlayedClientOverlay.Create(all, pack);
        return pack;
    }
}
