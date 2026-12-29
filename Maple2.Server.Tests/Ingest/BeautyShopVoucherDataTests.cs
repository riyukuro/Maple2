using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Xml;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every beauty shop of the server pack names the tag that the voucher it shows (displayCouponID) has in the client's item
// data, on either data set. Needs MS2_DATA_FOLDER: Assert.Ignore without it.
[NonParallelizable]
public class BeautyShopVoucherDataTests {
    [Test]
    public void EveryShopNamesTheTagOfTheVoucherItShows() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d and Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
        using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        Filter.Load(xml, locale, env);
        FeatureLevels.Apply();
        var mapper = new ServerTableMapper(server, xml);
        var table = (BeautyShopTable) typeof(ServerTableMapper).GetMethod("ParseBeautyShops", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(mapper, null)!;

        Dictionary<int, ItemTag> tags = table.Entries.Values.Where(shop => shop.CouponTag != ItemTag.None).ToDictionary(shop => shop.Id, shop => shop.CouponTag);
        Assert.Multiple(() => {
            Assert.That(tags, Is.EquivalentTo(new Dictionary<int, ItemTag> {
                [500] = ItemTag.beauty_face, [501] = ItemTag.beauty_skin, [504] = ItemTag.beauty_hair, [505] = ItemTag.beauty_makeup,
                [506] = ItemTag.beauty_itemcolor, [508] = ItemTag.beauty_hair_special,
            }));
            foreach (BeautyShopMetadata shop in table.Entries.Values) {
                Assert.That(shop.CouponId == 0, Is.EqualTo(shop.CouponTag == ItemTag.None), $"shop {shop.Id} shows a voucher and names its tag, or neither");
                if (shop.CouponId != 0) {
                    Assert.That(StringTag(xml, shop.CouponId), Is.EqualTo(shop.CouponTag.ToString()), $"voucher {shop.CouponId} of shop {shop.Id}");
                }
            }
        });
    }

    // Rows stored before the list of numbers was dropped still hold it (SubType): they load, and lose nothing else.
    [Test]
    public void ARowStoredWithTheOldNumberLoads() {
        var cost = new BeautyShopCostMetadata(ShopCurrencyType.Meret, 170, "icon", 0);
        var shop = new BeautyShopMetadata(504, BeautyShopCategory.Hair, cost, cost, true, true, 20300246, 20300035, ItemTag.beauty_hair, [], []);
        string now = JsonSerializer.Serialize(shop, PropertyBuilderExtensions.Options);
        string old = now.Replace("\"Category\":", "\"SubType\":17,\"Category\":");
        Assert.That(old, Is.Not.EqualTo(now));

        BeautyShopMetadata read = JsonSerializer.Deserialize<BeautyShopMetadata>(old, PropertyBuilderExtensions.Options)!;

        Assert.That(JsonSerializer.Serialize(read, PropertyBuilderExtensions.Options), Is.EqualTo(now));
        Assert.That((read.Id, read.CouponTag, read.CouponId), Is.EqualTo((504, ItemTag.beauty_hair, 20300035)));
    }

    private static string? StringTag(M2dReader xml, int itemId) {
        string name = $"item/{itemId / 10000000}/{itemId / 100000 % 100:00}/{itemId}.xml";
        XmlDocument item = xml.GetXmlDocument(xml.Files.Single(file => file.Name.Equals(name, StringComparison.OrdinalIgnoreCase)));
        return item.SelectSingleNode("/ms2/environment/basic/@stringTag")?.Value;
    }
}
