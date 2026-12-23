using System;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Ingest;

// The price of a lapenshard upgrade is the played client's when LOCALE is not the data pack's region: the KR client asks
// for chaos onyx and onyx beside the crystals, the NA pack's rows have the crystals only.
[NonParallelizable]
public class LapenshardUpgradeIngestTests {
    private const string Row = """<ms2><key ItemId="41000015" LapenLevel="5" LapenGroupID="41000011" EquipPart="1" NextItemID="41000016" meso="1500000" GroupLapenshardMinCount="8" IngredientItemID1="40100002:RedCrystal" IngredientCount1="78" /></ms2>""";

    private static readonly string PlayedRow = Row.Replace(" /></ms2>",
        """ IngredientItemID2="40100024:ChaosOnix" IngredientCount2="235" IngredientItemID3="40100023:Onix" IngredientCount3="8333" /></ms2>""");

    private static string Pack(string root, string name, string region, string xml) {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(dir, "table", region));
        System.IO.File.WriteAllText(Path.Combine(dir, "table", region, "itemlapenshardupgrade.xml"), xml);
        string m2d = Path.Combine(root, $"{name}.m2d");
        PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
        return m2d;
    }

    private static LapenshardUpgradeTable Parse(M2dReader data, M2dReader? played, string locale) {
        var mapper = new TableMapper(data, "en", played, null, locale);
        return (LapenshardUpgradeTable) typeof(TableMapper).GetMethod("ParseLapenshardUpgradeTable", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;
    }

    private static string Ingredients(LapenshardUpgradeTable.Entry entry) => string.Join(' ', entry.Ingredients.Select(ingredient => $"{ingredient.ItemTag}:{ingredient.Amount}"));

    // Under the pack's own region the pack's price stays, whatever the played client has.
    [TestCase("KR", "RedCrystal:78 ChaosOnix:235 Onix:8333")]
    [TestCase("NA", "RedCrystal:78")]
    public void Price_IsThePlayedClients(string locale, string ingredients) {
        string oldLocale = FeatureLocaleFilter.Locale;
        string root = Directory.CreateTempSubdirectory("ms2-lapenshard-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = locale;
            using var data = new M2dReader(Pack(root, "data", "na", Row));
            using var played = new M2dReader(Pack(root, "played", "kr", PlayedRow));
            PackTables.Load(data, locale);
            LapenshardUpgradeTable.Entry entry = Parse(data, played, locale).Entries[41000015];
            Assert.Multiple(() => {
                Assert.That(Ingredients(entry), Is.EqualTo(ingredients));
                Assert.That((entry.Level, entry.GroupId, entry.NextItemId, entry.RequireCount, entry.Meso), Is.EqualTo(((int) 5, 41000011, 41000016, 8, 1500000L)));
            });
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    // A sale event lowers the crystals alone (CItemLapenshardData::GetIngredients, itemlapensharddata.cpp:126).
    [TestCase(ItemTag.RedCrystal, 78, 39)]
    [TestCase(ItemTag.ChaosOnix, 235, 235)]
    [TestCase(ItemTag.Onix, 8333, 8333)]
    public void Sale_LowersTheCrystalsOnly(ItemTag tag, int amount, int expected) {
        Assert.That(LapenshardRules.SaleIngredientAmount(tag, amount, 5000), Is.EqualTo(expected));
    }

    // The whole table, with and without the played client: the same shards with the same level, group, next item, meso,
    // fodder and crystals; on KR chaos onyx and onyx come to them.
    [Test]
    public void OverTheData_OnlyOnyxIsAdded() {
        string xml = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? "", "Xml.m2d");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (!System.IO.File.Exists(xml)) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string error), Is.True, error);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        using var data = new M2dReader(xml);
        using M2dReader? played = System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Maple2.File.Parser.Tools.Filter.Load(data, locale, env);
        FeatureLevels.Apply();
        PackTables.Load(data, locale);

        LapenshardUpgradeTable pack = Parse(data, null, locale);
        LapenshardUpgradeTable now = Parse(data, played, locale);
        int chaosOnyx = Rows(ItemTag.ChaosOnix);
        int onyx = Rows(ItemTag.Onix);
        TestContext.Out.WriteLine($"{locale}: {pack.Entries.Count} rows from the pack, {now.Entries.Count} now, {chaosOnyx} with chaos onyx, {onyx} with onyx");
        Assert.Multiple(() => {
            Assert.That(pack.Entries, Is.Not.Empty);
            Assert.That(now.Entries.Select(Base), Is.EquivalentTo(pack.Entries.Select(Base)));
            Assert.That(chaosOnyx > 0 && onyx > 0, Is.EqualTo(played != null && locale == "KR"));
        });

        int Rows(ItemTag tag) => now.Entries.Values.Count(entry => entry.Ingredients.Any(ingredient => ingredient.ItemTag == tag));
    }

    private static string Base(System.Collections.Generic.KeyValuePair<int, LapenshardUpgradeTable.Entry> row) {
        LapenshardUpgradeTable.Entry entry = row.Value;
        string crystals = Ingredients(entry with { Ingredients = entry.Ingredients.Where(ingredient => ingredient.ItemTag is not (ItemTag.ChaosOnix or ItemTag.Onix)).ToList() });
        return $"{row.Key} {entry.Level} {entry.GroupId} {entry.NextItemId} {entry.RequireCount} {entry.Meso} {crystals}";
    }
}
