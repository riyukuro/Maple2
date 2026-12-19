using System;
using System.Collections.Generic;
using System.IO;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// The option ids of each item as the client reads them: the <environment> it keeps under the ingest's locale, the
// first item of an id, the fallback attribute names, the equip subtype of a type 1 item and a type 11 pet.
[NonParallelizable]
public class ClientItemOptionsTests {
    private string oldLocale = "";
    private Dictionary<string, int> oldFeatures = new();
    private string root = "";

    [SetUp]
    public void SetUp() {
        oldLocale = FeatureLocaleFilter.Locale;
        oldFeatures = FeatureLocaleFilter.Features;
        FeatureLocaleFilter.Features = new Dictionary<string, int>();
        root = Directory.CreateTempSubdirectory("ms2-client-item-options-").FullName;
    }

    [TearDown]
    public void TearDown() {
        FeatureLocaleFilter.Locale = oldLocale;
        FeatureLocaleFilter.Features = oldFeatures;
        Directory.Delete(root, true);
    }

    private const string Items = """
        <ms2>
          <item id="15200151">
            <environment locale="KR"><option constantID="15200151" optionLevelFactor="50" /><property type="1" subtype="52" /></environment>
            <environment locale="NA"><option constant="15200152" random="9152" optionLevel="3" /><property type="1" subtype="52" /></environment>
          </item>
          <item id="15200151"><environment><option constantID="1" /></environment></item>
          <item id="61000001"><environment><option constantID="61000001" /><property type="11" subtype="3" /></environment></item>
          <item id="20000001"><environment><option optionLevel="5" /></environment></item>
        </ms2>
        """;

    private Dictionary<int, ItemMetadataClientOption> Read(string locale) {
        FeatureLocaleFilter.Locale = locale;
        using var pack = new M2dReader(TestPacks.Create(root, $"data-{locale}", ("itemdata/152.xml", Items)));
        return ClientItemOptions.Read(pack, ClientListedRows.Available);
    }

    [Test]
    public void Read_KeepsTheLocalesEnvironment() {
        Dictionary<int, ItemMetadataClientOption> kr = Read("KR");
        Assert.That(kr[15200151], Is.EqualTo(new ItemMetadataClientOption(15200151, 0, 1, 50, 52, false)));
        Assert.That(kr[15200151].LevelFactor, Is.EqualTo(50));
        Assert.That(kr[61000001], Is.EqualTo(new ItemMetadataClientOption(61000001, 0, 1, 0, 0, true)), "a pet; no subtype off type 1");
        Assert.That(kr.ContainsKey(20000001), Is.False, "no constantID or randomID");

        Dictionary<int, ItemMetadataClientOption> na = Read("NA");
        Assert.That(na[15200151], Is.EqualTo(new ItemMetadataClientOption(15200152, 9152, 3, 0, 52, false)));
        Assert.That(na[15200151].LevelFactor, Is.EqualTo(3));
    }
}

// The cites against the data: on KR (the played client's tables) the legendary staff 15200151 takes its client row,
// 5519~5839 weapon attack at rarity 5 and no random option; on NA (GMS2 data, no client option tables) the server
// pack's options stay.
[NonParallelizable]
public class ItemClientOptionDataTests {
    [Test]
    public void Kr_TheLegendaryStaffTakesItsClientRow() {
        using PlayedClientData data = PlayedClientData.Open();
        if (data.Locale != "KR") {
            Assert.Ignore("a KR cite");
        }
        ClientItemOptionTable table = ClientItemOptions.Table(data.Played, data.Xml);
        Assert.That(table.Constants.Count, Is.GreaterThan(4000), "constant codes (4013 in the KR data)");
        Assert.That(table.Randoms, Is.Not.Empty);
        Assert.That(table.Variations, Is.Not.Empty);
        ItemMetadataClientOption client = ClientItemOptions.Read(data.Played, ClientListedRows.Available)[15200151];
        Assert.That((client.ConstantId, client.RandomId), Is.EqualTo((15200151, 0)));

        var test = new TestGameSession();
        test.SetTable(table);
        var calculator = new ItemStatsCalculator { TableMetadata = test.TableMetadata };
        ItemMetadata metadata = TestGameSession.Metadata(15200151, slot: EquipSlot.RH, type: 1, slotMax: 1);
        ItemStats stats = calculator.GetStats(new Item(metadata with { ClientOption = client }, 5))!;
        ItemStats.Option constant = stats[ItemStats.Type.Constant];
        Assert.Multiple(() => {
            Assert.That(constant.Basic[BasicAttribute.MinWeaponAtk].Value, Is.EqualTo(5519));
            Assert.That(constant.Basic[BasicAttribute.MaxWeaponAtk].Value, Is.EqualTo(5839));
            Assert.That(stats[ItemStats.Type.Random].Count, Is.Zero);
            Assert.That(stats[ItemStats.Type.Static].Count, Is.Zero);
        });
    }

    // The client's special ability ids the option tables use mean on the server what they mean in the client: each id
    // ClientStatNames.SpecialIds lists has the client's name and value type at that row of specialabilitystringtable,
    // and every other id the tables use is the SpecialAttribute the ingest maps the client's name to.
    [Test]
    public void Kr_SpecialIdsMeanTheClientsStat() {
        using PlayedClientData data = PlayedClientData.Open();
        if (data.Locale != "KR") {
            Assert.Ignore("a KR cite");
        }
        string[] names = Ms2.Formats.Tables.OptionNameTable.Read(ClientTableFiles.Root(data.Played, data.Xml, "specialabilitystringtable.xml")!,
            Ms2.Formats.Tables.OptionNameTable.SpecialCount);
        var types = new ClientSpecialAbility(data.Played, data.Xml);
        Assert.Multiple(() => {
            foreach ((int id, (string name, bool rate)) in ClientStatNames.SpecialIds) {
                Assert.That(names[id], Is.EqualTo(name).IgnoreCase, $"special id {id}");
                Assert.That(types.Rate(name), Is.EqualTo(rate), $"value type of {name}");
            }
        });

        ClientItemOptionTable table = ClientItemOptions.Table(data.Played, data.Xml);
        var used = new SortedDictionary<int, string>();
        foreach (ClientItemOptionTable.ConstantRank[] ranks in table.Constants.Values) {
            foreach (ClientItemOptionTable.ConstantRank rank in ranks) {
                foreach (ClientItemOptionTable.ConstantValue value in rank.Values) {
                    if (value.Stat == -1) {
                        used[value.Special] = value.Name;
                    }
                }
            }
        }
        foreach (ClientItemOptionTable.RandomOption random in table.Randoms.Values) {
            foreach (ClientItemOptionTable.RandomValue value in random.Values) {
                if (value.Stat == -1) {
                    used[value.Special] = value.Name;
                }
            }
        }
        Assert.That(used.ContainsKey(6), Is.True, "wapRate on the weapon attack gemstones");
        Assert.Multiple(() => {
            foreach ((int id, string name) in used) {
                if (ClientStatNames.SpecialIds.TryGetValue(id, out (string Name, bool Rate) entry)) {
                    Assert.That(name, Is.EqualTo(entry.Name).IgnoreCase, $"special id {id}");
                } else {
                    Assert.That(ClientSpecialAbility.SpecialAttributeOf(name), Is.EqualTo((SpecialAttribute) id), $"special id {id} ({name})");
                }
            }
        });
    }

    [Test]
    public void Na_HasNoClientOptionTables() {
        string? folder = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(folder) || !System.IO.File.Exists(Path.Combine(folder, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data folder with Xml.m2d");
        }
        if (!Maple2.Tools.Locale.TryRead(out string locale, out string _) || locale != "NA") {
            Assert.Ignore("an NA cite");
        }
        using var xml = new M2dReader(Path.Combine(folder!, "Xml.m2d"));
        ClientItemOptionTable table = ClientItemOptions.Table(null, xml);
        Assert.That(table.Constants, Is.Empty);
        Assert.That(table.Randoms, Is.Empty);
    }
}
