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
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every item the ingest maps from the data pack (with the played client's itemdata when MS2_PLAYED_CLIENT_XML names
// one) keeps its life termTag (ItemPeriod::Load, commonfiles/itemdatastruct.cpp:811) as its own item file (or the
// played client's row for an item the pack lacks) gives it, and the end of the server pack's TermTag term of that name
// (ItemMetadataLife.TermEnd). Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d and Server.m2d): the test
// calls Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class ItemTermTagIngestDataTests {
    // Any environment's life termTag of an item element.
    private static string Raw(XmlElement item) =>
        item.SelectNodes("environment/life")?.OfType<XmlElement>().Select(life => life.GetAttribute("termTag"))
            .FirstOrDefault(tag => tag.Length > 0) ?? string.Empty;

    [Test]
    public void EveryItem_KeepsItsTermTag() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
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

            // The raw values: the played client's itemdata rows first, then the pack's item files, which win (the
            // mapper takes a played row only for an item the pack lacks).
            var raw = new Dictionary<int, string>();
            if (played != null) {
                foreach (PackFileEntry file in played.Files.Where(file => PlayedClientItems.IsItemFile(file.Name))) {
                    foreach (XmlElement item in played.GetXmlDocument(file).DocumentElement?.SelectNodes("item")?.OfType<XmlElement>() ?? []) {
                        if (int.TryParse(item.GetAttribute("id"), out int id) && id != 0 && !raw.ContainsKey(id)) {
                            raw[id] = Raw(item);
                        }
                    }
                }
            }
            foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("item/", StringComparison.OrdinalIgnoreCase))) {
                if (!int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id)) {
                    continue;
                }
                raw[id] = reader.GetString(file).Contains("termTag", StringComparison.Ordinal) && reader.GetXmlDocument(file).DocumentElement is { } element
                    ? Raw(element)
                    : string.Empty;
            }

            var items = new ItemMapper(reader, "en", false, played, serverReader: server);
            items.Process();
            // The term's end each item keeps, from the server pack's TermTag table (the one the servers load).
            TermTagTable terms = ServerTableMapper.ReadTermTag(server);
            var wrong = new List<string>();
            int checkedRows = 0, withTag = 0, withEnd = 0;
            foreach (ItemMetadata item in items.Results) {
                if (!raw.TryGetValue(item.Id, out string? expected)) {
                    continue;
                }
                checkedRows++;
                withTag += expected.Length > 0 ? 1 : 0;
                withEnd += item.Life.TermEnd > 0 ? 1 : 0;
                if (item.Life.TermTag != expected) {
                    wrong.Add($"{item.Id}: '{item.Life.TermTag}', xml '{expected}'");
                }
                if (item.Life.TermEnd != ItemTermTags.End(terms, expected)) {
                    wrong.Add($"{item.Id}: term end {item.Life.TermEnd}, table {ItemTermTags.End(terms, expected)}");
                }
            }
            TestContext.Progress.WriteLine($"items {items.Results.Count()}, checked {checkedRows}, with a termTag {withTag}: "
                + string.Join(", ", items.Results.Where(item => item.Life.TermTag.Length > 0).Select(item => $"{item.Id} {item.Life.TermTag} (ends {item.Life.TermEnd})")));
            Assert.Multiple(() => {
                Assert.That(checkedRows, Is.GreaterThan(0));
                if (played != null) {
                    Assert.That(withTag, Is.GreaterThan(0), "no item of the played client has a termTag");
                    Assert.That(withEnd, Is.GreaterThan(0), "no item of a termTag found its term in the server pack's TermTag table");
                }
                Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(20)));
            });
        } finally {
            FeatureLocaleFilter.Features = features;
            played?.Dispose();
        }
    }
}
