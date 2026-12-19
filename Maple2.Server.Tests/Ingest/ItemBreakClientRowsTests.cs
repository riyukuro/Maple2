using System.Collections.Generic;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// LOCALE=KR over the NA pack: the dismantle ingredients take the played client's table/itembreakingredient.xml. An item
// only the client lists is added, an item both list takes the client's ingredients. Synthetic rows.
[NonParallelizable]
public class ItemBreakClientRowsTests {
    private Dictionary<string, int> oldFeatures = null!;
    private string oldLocale = null!;

    [SetUp]
    public void SetFilter() {
        oldFeatures = FeatureLocaleFilter.Features;
        oldLocale = FeatureLocaleFilter.Locale;
        FeatureLocaleFilter.Locale = "KR";
        FeatureLocaleFilter.Features = new Dictionary<string, int>();
    }

    [TearDown]
    public void RestoreFilter() {
        FeatureLocaleFilter.Features = oldFeatures;
        FeatureLocaleFilter.Locale = oldLocale;
    }

    private const string Pack = """
        <ms2>
          <item ItemID="40200001" IngredientItemID1="40300001" IngredientCount1="20" feature="" />
          <item ItemID="13140036" IngredientItemID1="40300100" IngredientCount1="1" />
          <item ItemID="40220121" IngredientItemID1="40300001" IngredientCount1="20" feature="" />
          <item ItemID="40220121" IngredientItemID1="40300003" IngredientCount1="10" feature="" />
          <item ItemID="13140054" IngredientItemID1="40300100" IngredientCount1="2" locale="CN" />
        </ms2>
        """;

    // Empty values are no values (the parser drops them first); 11301380's feature is off. 40220121 is listed twice in
    // both copies, alike: row for row, nothing changes. The pack has 13140054 for another region only.
    private const string Client = """
        <ms2>
          <item ItemID="40200001" IngredientItemID1="40300001" IngredientCount1="20" feature="" />
          <item ItemID="13140036" IngredientItemID1="40300200" IngredientCount1="1" feature="" />
          <item ItemID="11301379" IngredientItemID1="40300001" IngredientCount1="5" IngredientItemID2="" IngredientCount2="" feature="" />
          <item ItemID="11301380" IngredientItemID1="40300001" IngredientCount1="5" feature="BreakOff01" />
          <item ItemID="40220121" IngredientItemID1="40300001" IngredientCount1="20" feature="" />
          <item ItemID="40220121" IngredientItemID1="40300003" IngredientCount1="10" feature="" />
          <item ItemID="13140054" IngredientItemID1="40300100" IngredientCount1="3" feature="" />
        </ms2>
        """;

    private static XmlDocument Doc(string xml) {
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    private static (int, int)[] Ingredients(ItemBreakTable table, int id) =>
        table.Entries[id].Select(ingredient => (ingredient.ItemId, ingredient.Amount)).ToArray();

    [Test]
    public void ItemBreaks_AddsTheItemsOnlyTheClientLists() {
        ItemBreakTable table = TableMapper.ItemBreaks(Pack, Doc(Client), "NA", out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(table.Entries.Keys, Is.EquivalentTo(new[] { 40200001, 13140036, 11301379, 40220121, 13140054 }));
            Assert.That(counts?.ClientOnlyIds, Is.EqualTo(new[] { "11301379" }));
            // The pack's row is for another region only: the client's row alone.
            Assert.That(counts?.AddedIds, Is.EqualTo(new[] { "13140054" }));
            Assert.That(Ingredients(table, 13140054), Is.EqualTo(new[] { (40300100, 3) }));
            Assert.That(Ingredients(table, 11301379), Is.EqualTo(new[] { (40300001, 5) }));
        });
    }

    [Test]
    public void ItemBreaks_TakesTheClientsIngredients() {
        ItemBreakTable table = TableMapper.ItemBreaks(Pack, Doc(Client), "NA", out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(Ingredients(table, 13140036), Is.EqualTo(new[] { (40300200, 1) }));
            Assert.That(Ingredients(table, 40200001), Is.EqualTo(new[] { (40300001, 20) }));
            Assert.That(Ingredients(table, 40220121), Is.EqualTo(new[] { (40300003, 10) }));
            Assert.That(counts?.Changed, Is.EqualTo(new[] { "13140036.IngredientItemID1 40300100->40300200" }));
        });
    }

    [Test]
    public void ItemBreaks_WithoutAPlayedClient_ReadsThePack() {
        ItemBreakTable table = TableMapper.ItemBreaks(Pack, null, "NA", out ClientListedRows.Counts? counts);
        Assert.Multiple(() => {
            Assert.That(counts, Is.Null);
            Assert.That(Ingredients(table, 13140036), Is.EqualTo(new[] { (40300100, 1) }));
        });
    }
}
