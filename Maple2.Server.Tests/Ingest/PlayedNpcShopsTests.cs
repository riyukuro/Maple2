using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The NPC's shop: the pack's, unless no shop table holds it and the played client's shop exists (PlayedNpcShops).
// Before, KR 11001271 and 11001273 (the blue and red star shops of 02010063) kept the pack's 155 and 156, which no
// shop table has, so their talk opened no shop (ShopManager.Load: shop not found); the played client names 153 and 154.
[NonParallelizable]
public class PlayedNpcShopsTests {
    private static readonly HashSet<int> Shops = [153, 154, 282, 500];

    [TestCase(155, 153, 153)] // the pack's shop is in no table, the client's is: the client's
    [TestCase(282, 305, 282)] // the pack's shop exists: it stays, also when the client's is missing (a CN shop)
    [TestCase(282, 153, 282)] // both exist: the pack's
    [TestCase(155, 305, 155)] // neither exists: the pack's
    [TestCase(0, 153, 153)] // no pack shop and a real client shop: the client's
    [TestCase(155, 0, 155)] // no client shop: the pack's
    [TestCase(500, 0, 500)] // a beauty shop stays
    public void Select_TakesTheClientShopOnlyForAMissingPackShop(int pack, int played, int expected) {
        Assert.That(PlayedNpcShops.Select(pack, played, Shops), Is.EqualTo(expected));
    }

    [Test]
    public void Select_WithoutTheNpcInThePlayedClient_KeepsThePackShop() {
        Assert.That(PlayedNpcShops.Select(155, null, Shops), Is.EqualTo(155));
    }

    // The shop of the <environment> the client keeps: a KR client keeps the row without a locale over a CN row, and
    // a row without shopId reads 0 (KR 11001002: only its CN row names shop 227).
    [Test]
    public void Read_TakesTheShopOfTheKeptEnvironment() {
        var document = new XmlDocument();
        document.LoadXml("""
            <ms2>
              <npc id="1"><environment feature="F" kind="13" shopId="153"/></npc>
              <npc id="2"><environment feature="F" kind="1"/><environment feature="F" locale="CN" kind="13" shopId="227"/></npc>
              <npc id="3"><environment feature="Off" shopId="154"/></npc>
            </ms2>
            """);
        Dictionary<int, int> shops = PlayedNpcShops.Read([document],
            environment => environment.GetAttribute("feature") != "Off" && environment.GetAttribute("locale") is "" or "KR",
            _ => 1, "KR");

        Assert.That(shops, Is.EquivalentTo(new Dictionary<int, int> { [1] = 153, [2] = 0 }));
    }

    // Every NPC row of the data as the ingest maps it: none names a shop that is in no shop table while the played
    // client's shop for it exists. KR with the played client takes 153 and 154 for the two star shop npcs and keeps
    // 11001003's 282. Rows still naming a missing shop are listed (the played client has none for them either).
    // Needs MS2_DATA_FOLDER (with Xml.m2d and Server.m2d); MS2_PLAYED_CLIENT_XML and LOCALE as the ingest takes them.
    [Test]
    public void EveryNpc_NamesAnExistingShopWhenThePlayedClientHasOne() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's when there is one.
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            HashSet<int> shopIds = NpcMapper.ShopIds(new ServerTableParser(server));
            Assert.That(shopIds, Is.Not.Empty);
            var mapper = new NpcMapper(xml, "en", played, shopIds);
            mapper.Process();
            Dictionary<int, NpcMetadata> npcs = mapper.Results.ToDictionary(npc => npc.Id);

            Dictionary<int, int> playedShops = new();
            if (played != null) {
                List<XmlDocument> npcFiles = played.Files.Where(file => PlayedClientNpcs.IsNpcFile(file.Name))
                    .Select(file => played.GetXmlDocument(file)).ToList();
                playedShops = PlayedNpcShops.Read(npcFiles,
                    environment => FeatureLocaleFilter.FeatureEnabled(environment.GetAttribute("feature")) && FeatureLocaleFilter.HasLocale(environment.GetAttribute("locale")),
                    feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
            }

            int withShop = 0;
            var wrong = new List<string>();
            var missing = new List<string>();
            foreach (NpcMetadata npc in npcs.Values.OrderBy(npc => npc.Id)) {
                int shop = npc.Basic.ShopId;
                if (shop == 0 || shopIds.Contains(shop)) {
                    withShop += shop == 0 ? 0 : 1;
                    continue;
                }
                if (playedShops.TryGetValue(npc.Id, out int playedShop) && shopIds.Contains(playedShop)) {
                    wrong.Add($"{npc.Id}: shop {shop}, played client {playedShop}");
                } else {
                    missing.Add($"{npc.Id}: shop {shop}");
                }
            }
            TestContext.Out.WriteLine($"{locale}: {npcs.Count} npcs, {withShop} with an existing shop, {missing.Count} naming a missing shop the played client does not fix:");
            missing.ForEach(line => TestContext.Out.WriteLine("  " + line));
            Assert.That(wrong, Is.Empty, "npcs whose shop is missing while the played client's exists");

            if (played != null && locale == "KR") {
                Assert.That(npcs[11001271].Basic.ShopId, Is.EqualTo(153), "blue star shop");
                Assert.That(npcs[11001273].Basic.ShopId, Is.EqualTo(154), "red star shop");
                Assert.That(npcs[11001003].Basic.ShopId, Is.EqualTo(282), "the pack's existing shop stays");
            }
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
