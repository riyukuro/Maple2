using System.Collections.Generic;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// LOCALE=KR over the NA pack: the enchant scrolls take the played client's table/enchantscroll.xml. A scroll only the
// client has is added when its feature is on, with the rates of the server pack's row of the same id. Synthetic rows.
[NonParallelizable]
public class EnchantScrollClientRowsTests {
    private Dictionary<string, int> oldFeatures = null!;
    private string oldLocale = null!;

    [SetUp]
    public void SetFilter() {
        oldFeatures = FeatureLocaleFilter.Features;
        oldLocale = FeatureLocaleFilter.Locale;
        FeatureLocaleFilter.Locale = "KR";
        FeatureLocaleFilter.Features = new Dictionary<string, int> { ["EnchantScroll5099A"] = 1 };
    }

    [TearDown]
    public void RestoreFilter() {
        FeatureLocaleFilter.Features = oldFeatures;
        FeatureLocaleFilter.Locale = oldLocale;
    }

    private const string Pack = """
        <ms2>
          <scroll id="10000001" scrollType="2" grade="0" minLv="20" maxLv="50" slot="30,31" rank="1,2,3,4" />
        </ms2>
        """;

    // 20994101 is listed twice (the client keeps the last available row); 20994102's feature is off.
    private const string Client = """
        <ms2>
          <scroll id="10000001" scrollType="2" grade="0" minLv="20" maxLv="50" slot="30,31" rank="1,2,3,4" />
          <scroll id="20994101" scrollType="1" grade="10" minLv="20" maxLv="99" slot="30,32,33" rank="1,2,3,4" feature="EnchantScroll5099A" />
          <scroll id="20994101" scrollType="1" grade="10" minLv="20" maxLv="99" slot="30,32,33" rank="1,2,3,4,5" feature="EnchantScroll5099A" locale="KR" />
          <scroll id="20994102" scrollType="1" grade="10" minLv="20" maxLv="99" slot="31,34" rank="1,2,3,4" feature="EnchantScrollOff01" />
        </ms2>
        """;

    private static readonly Dictionary<int, ServerEnchantScroll.Entry> ServerRows = new() {
        [20994101] = new ServerEnchantScroll.Entry([10], [10000], false),
    };

    private static XmlDocument Doc(string xml) {
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    [Test]
    public void EnchantScrolls_AddsTheScrollsOnlyTheClientHas() {
        EnchantScrollTable table = TableMapper.EnchantScrolls(Pack, Doc(Client), "NA", ServerRows, out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 10000001, 20994101 }));
            Assert.That(counts?.ClientOnlyIds, Is.EqualTo(new[] { "20994101" }));
            EnchantScrollMetadata added = table.Entries[20994101];
            Assert.That(added.Type, Is.EqualTo((EnchantScrollType) 1));
            Assert.That(added.Enchants, Is.EqualTo(new[] { 10 }));
            Assert.That(added.MinLevel, Is.EqualTo(20));
            Assert.That(added.MaxLevel, Is.EqualTo(99));
            Assert.That(added.Rarities, Is.EqualTo(new[] { 1, 2, 3, 4, 5 }));
            Assert.That(added.Rates, Is.EqualTo(new[] { 10000 }));
        });
    }

    // Feature twins: the scroll's row without a feature and its row with one, in both copies. Each pack row takes the
    // client row of its own feature; only the featureless row differs.
    private const string TwinPack = """
        <ms2>
          <scroll id="11000001" scrollType="3" grade="6" minLv="48" maxLv="50" slot="30,31" rank="1,2,3,4" />
          <scroll id="11000001" scrollType="3" grade="6" minLv="48" maxLv="50" slot="30,31,13" rank="1,2,3,4" feature="EnchantScroll5099A" />
        </ms2>
        """;

    private const string TwinClient = """
        <ms2>
          <scroll id="11000001" scrollType="3" grade="6" minLv="48" maxLv="50" slot="30,32" rank="1,2,3,4" />
          <scroll id="11000001" scrollType="3" grade="6" minLv="48" maxLv="50" slot="30,31,13" rank="1,2,3,4" feature="EnchantScroll5099A" />
        </ms2>
        """;

    [Test]
    public void EnchantScrolls_FeatureTwinsTakeTheirOwnClientRow() {
        TableMapper.EnchantScrolls(TwinPack, Doc(TwinClient), "NA", ServerRows, out ClientListedRows.Counts? counts);
        Assert.That(counts?.Changed, Is.EqualTo(new[] { "11000001.slot 30,31->30,32" }));
    }

    [Test]
    public void EnchantScrolls_WithoutAPlayedClient_ReadsThePack() {
        EnchantScrollTable table = TableMapper.EnchantScrolls(Pack, null, "NA", ServerRows, out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(counts, Is.Null);
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 10000001 }));
        });
    }
}
