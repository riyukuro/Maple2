using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Xml.Table.Server;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using ParserDay = Maple2.File.Parser.Enum.DayOfWeek;

namespace Maple2.Server.Tests.Ingest;

// What the ingest cannot take of a table is one line of its output with a count. Made-up tables.
[NonParallelizable]
public class DroppedRowsTests {
    private static string Read(string path, string xml, Func<M2dReader, object> mapper, string method, out object table) {
        string oldLocale = FeatureLocaleFilter.Locale;
        TextWriter console = Console.Out;
        string root = Directory.CreateTempSubdirectory("ms2-dropped-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = "NA";
            // Names as given: the parsers ask for table/Server with its capital.
            string file = Path.Combine(root, "table.xml"), other = Path.Combine(root, "other.xml"), pack = Path.Combine(root, "data.m2d");
            System.IO.File.WriteAllText(file, xml);
            System.IO.File.WriteAllText(other, "<ms2 />");
            PlayedClientOverlay.CreateInOrder([new PlayedClientOverlay.NamedFile(path, file), new PlayedClientOverlay.NamedFile("table/na/other.xml", other)], pack);
            using var data = new M2dReader(pack);
            PackTables.Load(data, "NA");
            object instance = mapper(data);
            var log = new StringWriter();
            Console.SetOut(log);
            table = instance.GetType().GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(instance, null)!;
            return log.ToString().Trim();
        } finally {
            Console.SetOut(console);
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    private static object Tables(M2dReader data) => new TableMapper(data, "en", null, null, "NA");

    [Test]
    public void SmartPush_OfAnUnknownType() {
        string log = Read("table/na/smartpush.xml", """
            <ms2><push id="1" actionType="additionalEffect" /><push id="2" actionType="other" /></ms2>
            """, Tables, "ParseSmartPushTable", out object table);
        Assert.That(log, Is.EqualTo("smartpush.xml: 1 pushes of an unknown actionType, they do nothing (2: other)"));
        Assert.That(((SmartPushTable) table).Entries.Values.Select(push => push.Type), Is.EqualTo(new[] { SmartPushType.additionalEffect, SmartPushType.none }));
    }

    [Test]
    public void Gemstone_IngredientOfNoCount() {
        string log = Read("table/na/itemgemstoneupgrade.xml", """
            <ms2><key ItemId="40200001" GemLevel="1" NextItemID="40200002" IngredientItemID1="40300001:DustBlue" IngredientCount1="80" IngredientItemID2="40300007:DustCyan" IngredientCount2="0" /></ms2>
            """, Tables, "ParseItemGemstoneUpgrade", out object table);
        Assert.That(log, Is.EqualTo("itemgemstoneupgrade.xml: 1 ingredients left out, of no count or no item (40200001: 40300007:DustCyan x 0)"));
        Assert.That(((GemstoneUpgradeTable) table).Entries[40200001].Ingredients, Has.Count.EqualTo(1));
    }

    [Test]
    public void OptionVariation_OfNoKnownStat() {
        string log = Read("table/itemoptionvariation.xml", """
            <ms2><option OptionName="str" OptionValueMin="1" OptionValueMax="13" OptionValueVariation="3" /><option OptionName="sid" OptionValueMin="1" OptionValueVariation="3" /></ms2>
            """, Tables, "ParseItemVariation", out _);
        Assert.That(log, Is.EqualTo("itemoptionvariation.xml: 1 options left out, of no known stat (sid)"));
    }

    [Test]
    public void ShopProduct_OfAnItemWithoutData() {
        string log = Read("table/Server/shop_game.xml", """
            <ms2><shop shopID="7"><item sn="1" id="999999991" grade="1" /></shop></ms2>
            """, data => new ServerTableMapper(data), "ParseShopItems", out _);
        Assert.That(log, Is.EqualTo("shop_game.xml: 1 products left out, their item has no data (999999991 in shop 7)"));
    }

    [Test]
    public void GlobalPortal_TakesTheFirstMapAndNamesTheRow() {
        var more = new List<string>();
        Assert.Multiple(() => {
            Assert.That(ServerTableMapper.PortalField(1, "one", [], more), Is.EqualTo(new GlobalPortalMetadata.Field("one", 0, 0)));
            Assert.That(ServerTableMapper.PortalField(1, "one", [61000023, 2], more), Is.EqualTo(new GlobalPortalMetadata.Field("one", 61000023, 2)));
            Assert.That(more, Is.Empty);
            Assert.That(ServerTableMapper.PortalField(2, "two", [61000023, 0, 61000024, 0], more), Is.EqualTo(new GlobalPortalMetadata.Field("two", 61000023, 0)));
            Assert.That(more, Is.EqualTo(new[] { "2: 2" }));
        });
    }

    // An unknown day is no Sunday; a row of unknown days alone does not become one for every day.
    [TestCase("2,9", new[] { DayOfWeek.Monday })]
    [TestCase("1,7", new[] { DayOfWeek.Sunday, DayOfWeek.Saturday })]
    [TestCase("9", new[] { DayOfWeek.Sunday })]
    [TestCase("", new DayOfWeek[0])]
    public void EventDays_LeaveOutAnUnknownDay(string days, DayOfWeek[] expected) {
        var data = new GameEvent { _dayOfWeek = days, eventStart = "2020-01-01-00-00", eventEnd = "2020-01-02-00-00" };
        Assert.That(ServerTableMapper.MapGameEvent(1, data, default, null!).ActiveDays, Is.EqualTo(expected));
    }

    [Test]
    public void Days_AreTheSystemsDays() {
        Assert.That(Enum.GetValues<ParserDay>().Where(day => day != ParserDay.unknown).Select(ParsedDays.Of), Is.EqualTo(Enum.GetValues<DayOfWeek>()));
    }

    [Test]
    public void Log_NamesTheFirstTenAndNothingForNone() {
        TextWriter console = Console.Out;
        var log = new StringWriter();
        try {
            Console.SetOut(log);
            DroppedRows.Log("a.xml", "rows", []);
            DroppedRows.Log("a.xml", "rows", Enumerable.Range(1, 12).Select(row => row.ToString()).ToArray());
        } finally {
            Console.SetOut(console);
        }
        Assert.That(log.ToString().Trim(), Is.EqualTo("a.xml: 12 rows (1, 2, 3, 4, 5, 6, 7, 8, 9, 10, ...)"));
    }
}
