using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The tables the ingest takes from the played client (PlayedTables.All): over the data, the ids that are stored are the
// ids that client shows, and a table it shows more of than the data pack has to be in that list or named here.
[NonParallelizable]
public class PlayedTablesIngestTests {
    // The stored ids of each table of the list that names its rows by one id.
    private static readonly IReadOnlyDictionary<string, Func<Source, IEnumerable<int>>> Stored = new Dictionary<string, Func<Source, IEnumerable<int>>> {
        ["autoactionpricepackage.xml"] = source => source.Read<AutoActionTable>("ParseAutoActionTable").Entries.Values.SelectMany(packages => packages.Keys),
        ["colorpalette.xml"] = source => source.Read<ColorPaletteTable>("ParseColorPaletteTable").Entries.Keys,
        ["dungeonconfig.xml"] = source => source.Read<DungeonConfigTable>("ParseDungeonConfigTable").MissionRanks.Keys,
        ["fishingrod.xml"] = source => source.Read<FishingRodTable>("ParseFishingRod").Entries.Keys,
        ["guildbuff.xml"] = source => source.Read<GuildTable>("ParseGuildTable").Buffs.Keys,
        ["itemlapenshardupgrade.xml"] = source => source.Read<LapenshardUpgradeTable>("ParseLapenshardUpgradeTable").Entries.Keys,
        ["itemremakescroll.xml"] = source => source.Read<ItemRemakeScrollTable>("ParseItemRemakeScrollTable").Entries.Keys,
        ["itemsocket.xml"] = source => source.Read<ItemSocketTable>("ParseItemSocketTable").Entries.Keys,
        ["nametagsymbol.xml"] = source => source.Read<InsigniaTable>("ParseInsigniaTable").Entries.Keys,
        ["rewardcontent.xml"] = source => source.Read<RewardContentTable>("ParseRewardContentTable").BaseEntries.Keys,
        ["rewardcontentitemtable.xml"] = source => source.Read<RewardContentTable>("ParseRewardContentTable").ItemEntries.Keys,
        ["shop_beautycoupon.xml"] = source => source.Read<ShopBeautyCouponTable>("ParseShopBeautyCouponTable").Entries.Keys,
        ["vipbenefiteffecttable.xml"] = source => source.Read<PremiumClubTable>("ParsePremiumClubTable").Buffs.Values.Select(buff => buff.Id),
        ["vipbenefititemtable.xml"] = source => source.Read<PremiumClubTable>("ParsePremiumClubTable").Items.Keys,
        ["vipgoodstable.xml"] = source => source.Read<PremiumClubTable>("ParsePremiumClubTable").Packages.Keys,
        ["petproperty.xml"] = source => source.Pets().Select(pet => pet.Id),
        ["interactobject.xml"] = source => source.Read<InteractObjectTable>("ParseInteractObject").Entries.Keys,
    };

    // The other tables of the list, each compared by its own test or read together with one of the above.
    private static readonly string[] OwnTest = [
        "fame.xml", "famedef.xml", "famelog.xml", "famepickmethod.xml", // FameTableIngestTests
        "guildnpc.xml", // GuildNpcIngestTests
        "newworldmap.xml", // WorldMap_IsTheEnvironmentTheClientDraws
        "rewardcontentexpstatictable.xml", "rewardcontentmesostatictable.xml", "rewardcontentmesotable.xml", // same rows in both
    ];

    // Tables the played client shows more of, read from it by a reader of their own.
    private static readonly string[] OwnReader = [
        "chapterbook.xml", "constants.xml", "dungeonmission.xml", "dungeonrankreward.xml", "dungeonrewardcoupon.xml", "dungeonroom.xml",
        "enchantscroll.xml", "enchantscrollrecipe.xml", "feature.xml", "feature_setting.xml", "fieldmetadata.xml", "gacha_info.xml",
        "instrumentcategoryinfo.xml", "instrumentinfo.xml", "itembreakingredient.xml", "itemenchanttransform.xml", "itemexchangescrolltable.xml",
        "itemextraction.xml", "itemmergeoptionbase.xml", "itemoptionvariation.xml", "job.xml", "magicpath.xml", "mapspawntag.xml",
        "masteryreceipe.xml", "multicontrol.xml", "questmasknpc.xml", "questmaskportal.xml", "setiteminfo.xml", "shop_maid.xml", "shop_ugcall.xml",
        "skillset.xml", "ugcdesign.xml", "userconditionevent.xml",
        "seasondata_arcade.xml", "seasondata_guildpvp.xml", "seasondata_pvp.xml",
        // Its server copy already has the client's rows.
        "fish.xml", "fishingspot.xml", "jobconditiontable.xml",
    ];

    // Tables the played client shows more of that stay the data pack's, each for the reason named.
    private static readonly string[] PackStays = [
        // Seasons no server code reads.
        "seasondata_darkstream.xml", "seasondata_ugcmapcommendation.xml", "seasondata_worldchampion.xml",
        // Pushes 10 to 13 gather for no item and no price, and no sender of them is known in the client.
        "smartpush.xml",
        // The rolls of an item's options, the server's own.
        "itemoptionvariation_acc.xml", "itemoptionvariation_armor.xml", "itemoptionvariation_pet.xml", "itemoptionvariation_weapon.xml",
    ];

    // Tables only the client reads.
    private static readonly string[] NotRead = [
        "attendgiftdata.xml", "banurl.xml", "charactercreateselect.xml", "coupleemotion.xml", "cubecategory.xml", "dungeoncategory.xml", "gamemenu.xml",
        "gamerankingcategory.xml", "itemdata.xml", "itemgemproperty_chareffect.xml", "itemgemproperty_effect.xml", "itemgemproperty_swim.xml",
        "itemwebfinder.xml", "keysetting.xml", "loadingimage.xml", "monsterwebfinder_mob.xml", "monsterwebfinder_npc.xml", "newworldmap_cloud.xml",
        "paybacktable.xml", "portalrandomtarget.xml", "recommendcontents.xml", "rewardpreview_boss.xml", "rewardpreview_dungeon.xml", "shadowbuff.xml",
        "shopcategory.xml", "sounddatatable_cn.xml", "sounddatatable_en.xml", "sounddatatable_kr.xml", "stateeffectpc.xml", "systemsound.xml",
        "titletag.xml", "uimaterialsound.xml",
    ];

    private sealed record Source(M2dReader Data, M2dReader? Played, string Locale) {
        public T Read<T>(string method) => (T) typeof(TableMapper).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(new TableMapper(Data, "en", Played, null, Locale), null)!;

        public IReadOnlyList<PetMetadata> Pets() {
            var mapper = new PetMapper(Data, Played);
            mapper.Process();
            return mapper.Results.ToList();
        }
    }

    [Test]
    public void EveryTableOfTheList_IsCompared() {
        Assert.Multiple(() => {
            Assert.That(PlayedTables.All.Where(table => table.Key != null).Select(table => table.File), Is.EquivalentTo(Stored.Keys));
            Assert.That(PlayedTables.All.Where(table => table.Key == null).Select(table => table.File), Is.EquivalentTo(OwnTest));
        });
    }

    // KR over the NA pack: the ids the played client shows, and beside them only what a merged or added table keeps of
    // the pack. Under the pack's own region nothing changes.
    [Test]
    public void OverTheData_StoredIdsAreTheOnesThePlayedClientShows() {
        using var packs = new Packs();
        var pack = new Source(packs.Data, null, packs.Locale);
        var now = new Source(packs.Data, packs.Played, packs.Locale);
        bool fromPlayed = packs.Played != null && packs.Locale == "KR";
        Assert.Multiple(() => {
            foreach (PlayedTables.Table table in PlayedTables.All.Where(table => table.Key != null)) {
                int[] before = Stored[table.File](pack).ToArray();
                int[] after = Stored[table.File](now).ToArray();
                TestContext.Out.WriteLine($"{packs.Locale} {table.File} ({table.Take}): {before.Length} ids from the pack, {after.Length} now, "
                    + $"added {string.Join(' ', after.Except(before))}; gone {string.Join(' ', before.Except(after))}");
                if (!fromPlayed) {
                    Assert.That(after, Is.EqualTo(before), table.File);
                    continue;
                }
                int[] shown = Shown(packs, table);
                Assert.That(shown, Is.Not.Empty, table.File);
                Assert.That(shown.Except(after), Is.Empty, $"{table.File}: shown by the client, not stored");
                if (table.Take == PlayedTables.Take.Whole) {
                    Assert.That(after.Except(shown), Is.Empty, $"{table.File}: stored, not shown by the client");
                } else {
                    Assert.That(before.Except(after), Is.Empty, $"{table.File}: a row of the pack is gone");
                }
            }
        });
    }

    // A table the played client shows a row or a value of that the data pack lacks is one the ingest reads from that
    // client, or one named above with its reason.
    [Test]
    public void OverTheData_NoOtherTableOfThePlayedClientDiffers() {
        using var packs = new Packs();
        if (packs.Played == null || packs.Locale != "KR") {
            Assert.Ignore("needs the played client's pack");
        }
        HashSet<string> named = PlayedTables.All.Select(table => table.File).Concat(OwnReader).Concat(PackStays).Concat(NotRead).ToHashSet();
        var differ = new List<string>();
        int compared = 0;
        foreach (string file in packs.Played!.Files.Select(file => file.Name).Where(name => name.StartsWith("table/") && name.EndsWith(".xml")).Select(Path.GetFileName).Distinct()!) {
            if (named.Contains(file) || file.StartsWith("guide_") || file == "guide.xml"
                || ClientListedRows.PlayedTable(packs.Data, PackTables.Locale, file) is not { } data
                || ClientListedRows.PlayedTable(packs.Played, "KR", file) is not { } client) {
                continue;
            }
            compared++;
            if (Elements(client).Except(Elements(data)).FirstOrDefault() is { } first) {
                differ.Add($"{file}: {first}");
            }
        }
        TestContext.Out.WriteLine($"{compared} tables compared");
        Assert.That(differ, Is.Empty);
    }

    // The crowd view counts the maps of the environment the client's world map draws.
    [Test]
    public void OverTheData_WorldMap_IsTheEnvironmentTheClientDraws() {
        using var packs = new Packs();
        int[] before = new Source(packs.Data, null, packs.Locale).Read<WorldMapTable>("ParseWorldMapTable").Entries.Select(map => map.Code).ToArray();
        int[] after = new Source(packs.Data, packs.Played, packs.Locale).Read<WorldMapTable>("ParseWorldMapTable").Entries.Select(map => map.Code).ToArray();
        TestContext.Out.WriteLine($"{packs.Locale} newworldmap.xml: {before.Length} maps from the pack, {after.Length} now, "
            + $"added {string.Join(' ', after.Except(before))}; gone {string.Join(' ', before.Except(after))}");
        Assert.That(before, Is.Not.Empty.And.EqualTo(Drawn(ClientListedRows.PlayedTable(packs.Data, PackTables.Locale, "newworldmap.xml")!)));
        if (packs.Played == null || packs.Locale != "KR") {
            Assert.That(after, Is.EqualTo(before));
            return;
        }
        Assert.That(after, Is.Not.Empty.And.EqualTo(Drawn(ClientListedRows.PlayedTable(packs.Played, packs.Locale, "newworldmap.xml")!)));

        // The public maps of the available environment of the highest feature, whichever version the pack is.
        static int[] Drawn(XmlDocument document) => document.DocumentElement!.ChildNodes.OfType<XmlElement>()
            .Where(row => row.Name == "environment" && ClientListedRows.Available(row))
            .MaxBy(row => FeatureLocaleFilter.Features.GetValueOrDefault(row.GetAttribute("feature")))!
            .ChildNodes.OfType<XmlElement>()
            .Where(row => row.Name == "map" && ClientListedRows.Available(row) && row.GetAttribute("public") is not ("" or "0"))
            .Select(row => int.Parse(row.GetAttribute("code"))).ToArray();
    }

    // A table taken whole loses what only the pack's rows say: no attribute the ingest reads may be the pack's alone.
    [Test]
    public void OverTheData_ATableTakenWholeLosesNoColumn() {
        using var packs = new Packs();
        if (packs.Played == null || packs.Locale != "KR") {
            Assert.Ignore("needs the played client's pack");
        }
        // The ingest reads none of these three (ItemRemakeScrollMetadata).
        string[] notRead = ["remakeScroll.representOpValue", "remakeScroll.mainOpKind", "remakeScroll.mainOpValue"];
        Assert.Multiple(() => {
            foreach (PlayedTables.Table table in PlayedTables.All.Where(table => table.Take == PlayedTables.Take.Whole)) {
                IEnumerable<string> lost = Columns(ClientListedRows.PlayedTable(packs.Data, PackTables.Locale, table.File)!)
                    .Except(Columns(ClientListedRows.PlayedTable(packs.Played, packs.Locale, table.File)!)).Except(notRead);
                Assert.That(lost, Is.Empty, table.File);
            }
        });

        static IEnumerable<string> Columns(XmlDocument document) => document.SelectNodes("//*")!.OfType<XmlElement>()
            .SelectMany(row => row.Attributes.OfType<XmlAttribute>().Where(attribute => attribute.Value.Length > 0).Select(attribute => $"{row.Name}.{attribute.Name}")).ToHashSet();
    }

    // The environment of the highest feature level is drawn, wherever it stands in the file.
    [Test]
    public void WorldMapEnvironment_IsTheHighestFeatures() {
        var document = new XmlDocument();
        document.LoadXml("""<ms2worldmap><environment feature="Low" /><environment feature="High" /><environment feature="Off" /><environment feature="Low" locale="KR" /></ms2worldmap>""");
        var levels = new Dictionary<string, int> { ["Low"] = 44, ["High"] = 55, ["Off"] = 99 };
        var pick = new Ms2.Formats.Tables.RowPick("KR", feature => levels[feature] < 90, feature => levels[feature]);
        Assert.That((string?) TableMapper.WorldMapEnvironment(document, pick)?.Attribute("feature"), Is.EqualTo("High"));
    }

    [Test]
    public void Parser_RefusesATableThatIsNotInTheList() {
        var tables = new PlayedTables(null!, null, "en", null!);
        Assert.Multiple(() => {
            Assert.That(() => tables.Parser("smartpush.xml"), Throws.ArgumentException);
            Assert.That(() => tables.Document("petproperty.xml"), Throws.ArgumentException);
        });
    }

    // A pet only the played client has is stored with its own code as its npc; a pet both have keeps the pack's npc.
    [Test]
    public void Pets_OfThePlayedClientAreAdded() {
        string oldLocale = FeatureLocaleFilter.Locale;
        string root = Directory.CreateTempSubdirectory("ms2-pet-test-").FullName;
        try {
            FeatureLocaleFilter.Locale = "KR";
            using var data = new M2dReader(Pack(root, "data", ("en/petname.xml", "<ms2 />"), ("table/na/other.xml", "<ms2 />"),
                ("table/petproperty.xml", """<ms2><pets code="60000001" npcID="60000009" slotNum="14" /></ms2>""")));
            using var played = new M2dReader(Pack(root, "played", ("table/petproperty.xml", """<ms2><pets code="60000001" slotNum="14" /><pets code="60000062" slotNum="14" /></ms2>""")));
            PackTables.Load(data, "KR");
            Assert.Multiple(() => {
                Assert.That(new Source(data, null, "KR").Pets().Select(pet => (pet.Id, pet.NpcId)), Is.EqualTo(new[] { (60000001, 60000009) }));
                Assert.That(new Source(data, played, "KR").Pets().Select(pet => (pet.Id, pet.NpcId)), Is.EqualTo(new[] { (60000001, 60000009), (60000062, 60000062) }));
            });
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    private static string Pack(string root, string name, params (string Path, string Xml)[] files) {
        string dir = Path.Combine(root, name);
        foreach ((string path, string xml) in files) {
            string file = Path.Combine(dir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            System.IO.File.WriteAllText(file, xml);
        }
        string m2d = Path.Combine(root, $"{name}.m2d");
        PlayedClientOverlay.Create(PlayedClientOverlay.Files([dir]), m2d);
        return m2d;
    }

    // The ids of the rows the played client's locale and features leave, each step of the path filtered.
    private static int[] Shown(Packs packs, PlayedTables.Table table) {
        IEnumerable<XmlElement> rows = [ClientListedRows.PlayedTable(packs.Played, packs.Locale, table.File)!.DocumentElement!];
        foreach (string step in table.Rows!.Split('/')) {
            rows = rows.SelectMany(row => row.ChildNodes.OfType<XmlElement>()).Where(row => row.Name == step && ClientListedRows.Available(row)).ToArray();
        }
        return rows.Select(row => int.Parse(row.GetAttribute(table.Key!))).Distinct().ToArray();
    }

    // Every element the locale and features leave, as its path and its set attributes.
    private static HashSet<string> Elements(XmlDocument document) {
        var results = new HashSet<string>();
        Add(document.DocumentElement!, "");
        return results;

        void Add(XmlElement parent, string path) {
            foreach (XmlElement element in parent.ChildNodes.OfType<XmlElement>().Where(ClientListedRows.Available)) {
                IEnumerable<string> attributes = element.Attributes.OfType<XmlAttribute>()
                    .Where(attribute => attribute.Value.Length > 0 && attribute.Name is not ("feature" or "locale")).Select(attribute => $"{attribute.Name}={attribute.Value}").Order();
                string text = $"{path}/{element.Name} {string.Join(' ', attributes)}";
                results.Add(text);
                Add(element, text);
            }
        }
    }

    // The data packs of the run, with the locale, features and pack region set as Program.cs sets them.
    private sealed class Packs : IDisposable {
        public readonly M2dReader Data;
        public readonly M2dReader? Played;
        public readonly string Locale;

        public Packs() {
            string xml = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? "", "Xml.m2d");
            string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
            if (!System.IO.File.Exists(xml)) {
                Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
            }
            Assert.That(Maple2.Tools.Locale.TryRead(out Locale, out string error), Is.True, error);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Data = new M2dReader(xml);
            Played = System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
            Maple2.File.Parser.Tools.Filter.Load(Data, Locale, env);
            FeatureLevels.Apply();
            PackTables.Load(Data, Locale);
        }

        public void Dispose() {
            Data.Dispose();
            Played?.Dispose();
        }
    }
}
