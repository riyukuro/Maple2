using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Parser.Xml.Table;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Server.Tests.Ingest;

// ClientTableRows: the client's item extraction, design, instrument and recipe rows, read as its loaders keep them.
// Synthetic rows.
public class ClientTableRowsTests {
    private static readonly ClientTables.RowPick Kr = new("KR", feature => feature != "Off", _ => 0);

    [Test]
    public void ItemExtraction_SkipsRowsWithoutAScrollCountAndTheLastRowWins() {
        XElement root = XElement.Parse("""
            <ms2>
              <key TargetItemID="100" TryCount="1" ScrollCount="1" ResultItemID="200" />
              <key TargetItemID="100" TryCount="3" ScrollCount="2" ResultItemID="201" />
              <key TargetItemID="101" TryCount="1" ScrollCount="0" ResultItemID="202" />
              <key TargetItemID="102" TryCount="1" ResultItemID="203" />
              <key TargetItemID="103" TryCount="2" ScrollCount="1" ResultItemID="204" locale="NA" feature="Off" />
            </ms2>
            """);

        Dictionary<int, ClientTableRows.Extraction> rows = ClientTableRows.ItemExtraction(root, out int skipped);

        Assert.That(rows, Is.EquivalentTo(new Dictionary<int, ClientTableRows.Extraction> {
            [100] = new(100, 3, 2, 201),
            // The loader tests no locale or feature on this table.
            [103] = new(103, 2, 1, 204),
        }));
        Assert.That(skipped, Is.EqualTo(2));
    }

    [Test]
    public void UgcDesigns_KeepsAvailableRowsWithAnItem() {
        XElement root = XElement.Parse("""
            <ms2>
              <list itemID="50400228" visible="1" itemGrade="1" priceType="1" price="100" salePrice="100" marketMinPrice="100" marketMaxPrice="0" />
              <list itemID="50400229" itemGrade="2" priceType="2" price="90" salePrice="80" marketMinPrice="1" marketMaxPrice="5000" feature="Off" />
              <list itemID="50400230" itemGrade="1" priceType="3" price="90" salePrice="80" locale="NA" />
              <list itemID="0" itemGrade="1" priceType="1" price="1" salePrice="1" />
              <list itemID="35200000" visible="0" itemGrade="1" priceType="0" price="5000" salePrice="4000" marketMinPrice="12abc" />
              <list itemID="13000070" itemGrade="1" priceType="0" price="10" salePrice="10" />
            </ms2>
            """);

        Dictionary<int, ClientTableRows.UgcDesign> rows = ClientTableRows.UgcDesigns(root, Kr);

        Assert.That(rows.Keys, Is.EquivalentTo(new[] { 50400228, 35200000, 13000070 }));
        Assert.That(rows[50400228], Is.EqualTo(new ClientTableRows.UgcDesign(50400228, 1, 1, 100, 100, 100, 0, true)));
        // A hidden row is kept (the blueprint dialog prices from it), and a row with no visible attribute is hidden.
        Assert.That((rows[35200000].Visible, rows[13000070].Visible), Is.EqualTo((false, false)));
        Assert.That(rows[35200000].MarketMinPrice, Is.EqualTo(12), "_atoi64 reads the leading number");
    }

    [Test]
    public void CreatePrice_IsTheSalePriceButTheBlueprintsPrice() {
        var design = new ClientTableRows.UgcDesign(50400228, 1, 1, 100, 80, 0, 0, true);
        var blueprint = new ClientTableRows.UgcDesign(35200000, 1, 0, 5000, 4000, 0, 0, false);
        Assert.That(ClientTableRows.CreatePrice(design, 35200000), Is.EqualTo(80));
        Assert.That(ClientTableRows.CreatePrice(blueprint, 35200000), Is.EqualTo(5000));
        // A sale price above the price is still the one the window charges.
        Assert.That(ClientTableRows.CreatePrice(design with { SalePrice = 150 }, 35200000), Is.EqualTo(150));
    }

    [Test]
    public void Instruments_KeepAvailableRowsAndTheirCategories() {
        XElement instruments = XElement.Parse("""
            <ms2>
              <instrument id="97" category="35" equipItemId="34000097" soloRelayScoreCount="10" />
              <instrument id="83" category="31" equipItemId="34000083" soloRelayScoreCount="10" feature="Off" />
              <instrument id="1" category="1" equipItemId="34000001" soloRelayScoreCount="5" locale="NA" />
            </ms2>
            """);
        XElement categories = XElement.Parse("""
            <ms2>
              <category id="35" GMId="24" percussionId="0" />
              <category id="31" GMId="40" percussionId="0" feature="Off" />
              <category id="35" GMId="25" percussionId="3" locale="KR" />
            </ms2>
            """);

        Assert.That(ClientTableRows.Instruments(instruments, Kr), Is.EquivalentTo(new Dictionary<int, ClientTableRows.Instrument> {
            [97] = new(97, 35, 34000097, 10),
        }));
        Assert.That(ClientTableRows.InstrumentCategories(categories, Kr), Is.EquivalentTo(new Dictionary<int, ClientTableRows.InstrumentCategory> {
            [35] = new(35, 25, 3),
        }));
    }

    // LoadInstruments keeps an instrument whose category has no row: it plays with MIDI program and percussion 0.
    // Before, the ingest left it out.
    [Test]
    public void InstrumentEntries_KeepAnInstrumentWithNoCategoryRow() {
        var instruments = new Dictionary<int, ClientTableRows.Instrument> {
            [97] = new(97, 35, 34000097, 10),
            [98] = new(98, 39, 34000098, 4),
        };
        var categories = new Dictionary<int, ClientTableRows.InstrumentCategory> { [35] = new(35, 25, 3) };

        Dictionary<int, InstrumentMetadata> entries = ClientTableRows.InstrumentEntries(instruments, categories, out int noCategory);

        Assert.That(entries, Is.EquivalentTo(new Dictionary<int, InstrumentMetadata> {
            [97] = new(97, 34000097, 10, 35, 25, 3),
            [98] = new(98, 34000098, 4, 39, 0, 0),
        }));
        Assert.That(noCategory, Is.EqualTo(1));
    }

    [Test]
    public void MasteryRecipes_TheLastAvailableRowOfAnIdWins() {
        XElement root = XElement.Parse("""
            <ms2>
              <receipe id="80000042" masteryType="10" highPropLimitCount="1" normalPropLimitCount="2" rewardMastery="5" />
              <receipe id="80000042" masteryType="10" highPropLimitCount="3" normalPropLimitCount="4" rewardMastery="6" locale="KR" />
              <receipe id="80000042" masteryType="10" highPropLimitCount="7" normalPropLimitCount="8" rewardMastery="9" locale="NA" />
              <receipe id="50000001" masteryType="1" highPropLimitCount="10" normalPropLimitCount="13" />
              <receipe id="70000012" masteryType="4" feature="Off" />
            </ms2>
            """);

        List<MasteryRecipe> recipes = ClientTableRows.MasteryRecipes(root, Kr);

        Assert.That(recipes.Select(recipe => ((int) recipe.id, recipe.highPropLimitCount, recipe.normalPropLimitCount)),
            Is.EquivalentTo(new[] { (80000042, 3, 4), (50000001, 10, 13) }));
    }

    [Test]
    public void Compare_CountsAddedKeptChangedAndDroppedRows() {
        var client = new Dictionary<int, (int A, int B)> { [1] = (1, 1), [2] = (2, 5), [3] = (3, 3) };
        var pack = new Dictionary<int, (int A, int B)> { [2] = (2, 2), [3] = (3, 3), [4] = (4, 4) };

        ClientTableRows.Diff diff = ClientTableRows.Compare(client, pack, ("A", row => row.A), ("B", row => row.B));

        Assert.That((diff.Rows, diff.Added, diff.Kept, diff.Changed, diff.Dropped), Is.EqualTo((3, 1, 2, 1, 1)));
        Assert.That(diff.Fields, Is.EqualTo(new[] { ("A", 0), ("B", 1) }));
        Assert.That((diff.AddedIds.Single(), diff.DroppedIds.Single()), Is.EqualTo((1, 4)));
    }
}
