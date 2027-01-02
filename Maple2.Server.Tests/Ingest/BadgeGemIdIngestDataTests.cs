using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Tools;
using Maple2.Tools.Extensions;

namespace Maple2.Server.Tests.Ingest;

// Every badge (item type 7) the ingest maps sends the gem data id the client creates its gem with (CItemGem::vfunc_4,
// commonfiles/itemgem.cpp:1004-1014): with a played client (MS2_PLAYED_CLIENT_XML) the <property param1> of its own item
// data (CItemData::GetParam1, itemdata.cpp:517), else the data pack's <gem property>; the item id when neither names one.
// A fishing rod badge's gem looks its rod up by it (CGemFishing::GetDataId, itemgem.cpp:784). The Korean
// client reads the id as an int, the global one as a string. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d): the test calls Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class BadgeGemIdIngestDataTests {
    [Test]
    public void EveryBadge_SendsTheClientsGemDataId() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        M2dReader? played = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's when there is one.
            Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
            Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? playedFeatures = FeatureLevels.PlayedEnabled(played, locale, env, out int level);
                Assert.That(playedFeatures != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
                FeatureLocaleFilter.Features = playedFeatures!;
            }
            PackTables.Load(reader, locale);

            // The ids each source names, read straight from the xml: the played client's badge rows' param1 (every
            // nonzero value any environment gives), else the pack's <gem property>.
            var expected = new Dictionary<int, HashSet<int>>();
            var notNumbers = new List<string>();
            if (played != null) {
                foreach (PackFileEntry file in played.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
                    foreach (XmlElement item in played.GetXmlDocument(file).DocumentElement?.SelectNodes("item")?.OfType<XmlElement>() ?? []) {
                        if (!int.TryParse(item.GetAttribute("id"), out int id)) continue;
                        foreach (XmlElement property in item.SelectNodes("environment/property")?.OfType<XmlElement>() ?? []) {
                            if (property.GetAttribute("type") == "7" && int.TryParse(property.GetAttribute("param1"), out int gem) && gem != 0) {
                                (expected.TryGetValue(id, out HashSet<int>? ids) ? ids : expected[id] = []).Add(gem);
                            }
                        }
                    }
                }
            } else {
                foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("item/7", StringComparison.OrdinalIgnoreCase))) {
                    if (!int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id)) continue;
                    foreach (XmlElement gem in reader.GetXmlDocument(file).DocumentElement?.SelectNodes("environment/gem")?.OfType<XmlElement>() ?? []) {
                        string property = gem.GetAttribute("property");
                        if (int.TryParse(property, out int gemId)) {
                            if (gemId != 0) (expected.TryGetValue(id, out HashSet<int>? ids) ? ids : expected[id] = []).Add(gemId);
                        } else if (property.Length > 0) {
                            notNumbers.Add($"{id}: {property}");
                        }
                    }
                }
            }

            var items = new ItemMapper(reader, "en", false, played);
            items.Process();
            List<ItemMetadata> badges = items.Results.Where(item => item.Property.Type == 7).ToList();
            var wrong = new List<string>();
            var changed = new SortedDictionary<int, List<string>>();
            int named = 0;
            foreach (ItemMetadata item in badges) {
                // The gem id the item's packet sends: Item.WriteTo's gem block (has, type, id) is where the item written
                // without a gem data id has its own id; nothing else of the item may change.
                var badge = new ItemBadge(item.Id);
                byte[] sentItem = Write(item), plain = Write(item with { Property = item.Property with { GemId = null } });
                byte[] plainId = GemId(item.Id);
                int at = plain.AsSpan().IndexOf((byte[]) [1, (byte) badge.Type, .. plainId]) + 2;
                if (at < 2 || !sentItem.AsSpan().StartsWith(plain.AsSpan(0, at)) || !TryReadGemId(sentItem, at, out int sent)
                    || !sentItem.AsSpan(at + GemId(sent).Length).SequenceEqual(plain.AsSpan(at + plainId.Length))) {
                    wrong.Add($"{item.Id}: the item's bytes differ outside its gem id");
                    continue;
                }
                HashSet<int>? ids = expected.GetValueOrDefault(item.Id);
                if (ids is { Count: 1 }) {
                    named++;
                    if (sent != ids.Single()) wrong.Add($"{item.Id}: sends {sent}, the xml names {ids.Single()}");
                } else if (sent != item.Id) {
                    wrong.Add($"{item.Id}: sends {sent}, the xml names {(ids == null ? "none" : string.Join("/", ids))}");
                }
                if (sent != item.Id) {
                    (changed.TryGetValue(item.Id / 100000, out List<string>? kind) ? kind : changed[item.Id / 100000] = []).Add($"{item.Id}->{sent}");
                }
            }
            TestContext.Progress.WriteLine($"badges {badges.Count}, {named} named by the xml, {changed.Values.Sum(kind => kind.Count)} send another id than the item id: "
                + string.Join("; ", changed.Select(kind => $"{kind.Key}: {kind.Value.Count} ({string.Join(", ", kind.Value.Take(8))})")));
            Assert.Multiple(() => {
                Assert.That(badges, Is.Not.Empty);
                Assert.That(notNumbers, Is.Empty, "a gem id that is no number is not imported");
                if (played != null && locale == "KR") {
                    // The rod badge of the gacha shop: its gem is fishing rod 32000028.
                    Assert.That(badges.SingleOrDefault(item => item.Id == 70700001)?.Property.GemId, Is.EqualTo(32000028));
                }
                Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(20)));
            });
        } finally {
            FeatureLocaleFilter.Features = features;
            played?.Dispose();
        }

        static byte[] GemId(int id) {
            var writer = new ByteWriter();
            if (ClientVersion.IsGms2) {
                writer.WriteUnicodeString(id.ToString());
            } else {
                writer.WriteInt(id);
            }
            return writer.ToArray();
        }

        static bool TryReadGemId(byte[] item, int at, out int id) {
            var reader = new ByteReader(item, at);
            if (ClientVersion.IsGms2) return int.TryParse(reader.ReadUnicodeString(), out id);
            id = reader.ReadInt();
            return true;
        }

        static byte[] Write(ItemMetadata metadata) {
            var writer = new ByteWriter();
            writer.WriteClass<Item>(new Item(metadata) { Amount = 1, Badge = new ItemBadge(metadata.Id) });
            return writer.ToArray();
        }
    }
}
