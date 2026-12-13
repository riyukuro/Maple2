using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Ingest;

// Every portal of every xblock of the data (MS2Portal and MS2TriggerPortal entities) keeps the entity's own
// MaskQuestID and MaskQuestState as the xblock gives them (CPortal::FUN_14169b650, portal.cpp:158-171) through the
// ingest's MapEntityMapper.MapPortal. Needs MS2_DATA_FOLDER (the client's Data folder, with Resource/Exported.m2d):
// the test calls Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class PortalMaskIngestDataTests {
    private sealed record Raw(string? Ids, string? States);

    [Test]
    public void EveryPortal_KeepsItsQuestMask() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder");
        }
        using var exported = new M2dReader(Path.Combine(root!, "Resource/Exported.m2d"));

        // The raw values: the entity's own MaskQuestID and MaskQuestState properties, by xblock and entity id. The files
        // are read and searched in parallel (the reader decrypts each entry on its own, as XBlockParser.Parallel does);
        // the dictionary is then filled in file order, so a repeated key keeps the last file's value as before.
        var raw = new Dictionary<(string, string), Raw>();
        IEnumerable<((string, string) Key, Raw Value)> found = exported.Files
            .Where(file => file.Name.StartsWith("xblock/", StringComparison.OrdinalIgnoreCase))
            .AsParallel().AsOrdered()
            .WithDegreeOfParallelism(Math.Min(4, Environment.ProcessorCount))
            .Select(file => RawMasks(exported, file))
            .AsSequential()
            .SelectMany(list => list);
        foreach (((string, string) key, Raw value) in found) {
            raw[key] = value;
        }

        // A few maps at a time (a parsed map is large until its portals are taken), and the heap given back after.
        List<(string XBlock, string EntityId, Portal Mapped)> portals = ExportedXBlocks.Parser(Path.Combine(root!, "Resource/Exported.m2d")).Parallel()
            .WithDegreeOfParallelism(Math.Min(4, Environment.ProcessorCount))
            .SelectMany(map => map.entities.OfType<IPortal>()
                .Select(portal => (map.xblock.ToLowerInvariant(), portal.EntityId.ToLowerInvariant(), MapEntityMapper.MapPortal(portal)))
                .ToList())
            .ToList();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

        var wrong = new List<string>();
        int masked = 0, valid = 0;
        foreach ((string xblock, string entityId, Portal mapped) in portals) {
            if (!raw.TryGetValue((xblock, entityId), out Raw? expected)) {
                continue;
            }
            masked++;
            valid += QuestMaskRules.Valid(QuestMaskRules.ParsePortalMask(mapped.MaskQuestId, mapped.MaskQuestState)) ? 1 : 0;
            if (expected.Ids != null && mapped.MaskQuestId != expected.Ids || expected.States != null && mapped.MaskQuestState != expected.States) {
                wrong.Add($"{xblock} portal {mapped.Id}: '{mapped.MaskQuestId}'/'{mapped.MaskQuestState}', xblock '{expected.Ids}'/'{expected.States}'");
            }
        }
        TestContext.Progress.WriteLine($"portals {portals.Count}, with a mask property {masked}, valid masks {valid}");
        Assert.Multiple(() => {
            Assert.That(portals, Is.Not.Empty);
            Assert.That(masked, Is.GreaterThan(0), "no portal of the data has a quest mask");
            Assert.That(wrong, Is.Empty, string.Join("\n", wrong.Take(20)));
        });
    }

    // One xblock file's entities with a MaskQuestID or MaskQuestState property, in document order.
    private static List<((string, string) Key, Raw Value)> RawMasks(M2dReader exported, PackFileEntry file) {
        string xblock = Path.GetFileNameWithoutExtension(file.Name).ToLowerInvariant();
        var list = new List<((string, string), Raw)>();
        foreach (XmlElement entity in exported.GetXmlDocument(file).SelectNodes("//entity")?.OfType<XmlElement>() ?? []) {
            string? Value(string name) => (entity.SelectSingleNode($"property[@name='{name}']/set") as XmlElement)?.GetAttribute("value");
            string? ids = Value("MaskQuestID");
            string? states = Value("MaskQuestState");
            if (ids != null || states != null) {
                list.Add(((xblock, entity.GetAttribute("id").ToLowerInvariant()), new Raw(ids, states)));
            }
        }
        return list;
    }
}
