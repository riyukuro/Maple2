using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Enum;
using Maple2.File.Parser.Xml.Table;

namespace Maple2.Server.Tests.Ingest;

// The guild npcs are the played client's when LOCALE is not the data pack's region: its guild window offers the rows of
// its own guildnpc.xml (uiguilddialog.cpp), and the NA pack has neither equip nor itemMerge.
[NonParallelizable]
public class GuildNpcIngestTests {
    private const string DataNpcs = """
        <ms2>
          <npc type="goods" level="1" upgradeCost="0" requireGuildLevel="2" requireHouseLevel="1" stringKey="2" />
          <npc type="goods" level="2" upgradeCost="30000000" requireGuildLevel="7" requireHouseLevel="2" stringKey="2" />
        </ms2>
        """;

    private static readonly string PlayedNpcs = DataNpcs.Replace("</ms2>", """
          <npc type="equip" level="1" upgradeCost="0" requireGuildLevel="4" requireHouseLevel="1" stringKey="1" />
          <npc type="equip" level="2" upgradeCost="30000000" requireGuildLevel="9" requireHouseLevel="2" stringKey="1" />
          <npc type="itemMerge" level="1" upgradeCost="0" requireGuildLevel="9" requireHouseLevel="2" stringKey="4" locale="KR" />
          <npc type="itemMerge" level="1" upgradeCost="5" requireGuildLevel="8" requireHouseLevel="2" stringKey="4" locale="CN" />
        </ms2>
        """);

    private static string Pack(string root, string name, string npcs) {
        string dir = Path.Combine(root, name);
        Directory.CreateDirectory(Path.Combine(dir, "table", "na"));
        System.IO.File.WriteAllText(Path.Combine(dir, "table", "na", "other.xml"), "<ms2 />"); // the pack's region folder
        System.IO.File.WriteAllText(Path.Combine(dir, "table", "guildnpc.xml"), npcs);
        string m2d = Path.Combine(root, $"{name}.m2d");
        PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
        return m2d;
    }

    // Each row the mapper reads as "type level guild level house level cost".
    private static string[] Rows(M2dReader data, M2dReader? played, string locale) {
        var tables = new PlayedTables(data, played, "en", PackTables.NewParser(data, "en"));
        return tables.Parser("guildnpc.xml").ParseGuildNpc()
            .SelectMany(group => group.Npcs.Select(npc => $"{group.Type} {npc.level} {npc.requireGuildLevel} {npc.requireHouseLevel} {npc.upgradeCost}"))
            .ToArray();
    }

    // Under the pack's own region the pack's rows stay, whatever the played client has.
    [TestCase("KR", "goods 1 2 1 0;goods 2 7 2 30000000;equip 1 4 1 0;equip 2 9 2 30000000;itemMerge 1 9 2 0")]
    [TestCase("NA", "goods 1 2 1 0;goods 2 7 2 30000000")]
    public void Npcs_AreThePlayedClients(string locale, string rows) {
        string oldLocale = FeatureLocaleFilter.Locale;
        string root = Directory.CreateTempSubdirectory("ms2-guildnpc-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = locale;
            using var data = new M2dReader(Pack(root, "data", DataNpcs));
            using var played = new M2dReader(Pack(root, "played", PlayedNpcs));
            PackTables.Load(data, "NA");
            Assert.That(Rows(data, played, locale), Is.EqualTo(rows.Split(';')));
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    // The whole table, with and without the played client: every row of the data pack stays, and equip 1 and 2 and
    // itemMerge 1 come on KR only.
    [Test]
    public void OverTheData_OnlyEquipAndItemMergeAreAdded() {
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

        string[] before = Rows(data, null, locale);
        string[] after = Rows(data, played, locale);
        TestContext.Out.WriteLine($"{locale}: {before.Length} rows from the pack, {after.Length} now");
        Assert.Multiple(() => {
            Assert.That(before, Is.Not.Empty);
            Assert.That(before.Except(after), Is.Empty);
            Assert.That(after.Except(before), Is.EquivalentTo(played != null && locale == "KR"
                ? new[] { "equip 1 4 1 0", "equip 2 9 2 30000000", "itemMerge 1 9 2 0" }
                : Array.Empty<string>()));
        });
    }
}
