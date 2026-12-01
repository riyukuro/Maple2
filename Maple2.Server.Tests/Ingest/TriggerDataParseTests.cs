using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// Every trigger script of the data pack, as the ingest writes it, goes through the loader the game server uses.
// A script that fails to load never runs: in the Bjorn dungeon (map 02000383) the door and barrier scripts held a
// dotted id list ("8300.8301.8302") that threw, so the whole file was dropped and the door never opened.
// Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d) and optionally MS2_PLAYED_CLIENT_XML (the played
// client's Xml.m2d), as the ingest takes them: every test here calls Assert.Ignore without a pack, so CI runs none of
// them.
[NonParallelizable]
public class TriggerDataParseTests {
    private static List<TriggerMetadata>? scripts;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (scripts != null) {
            return;
        }
        using var dataReader = new M2dReader(Path.Combine(root, "Xml.m2d"));
        M2dReader? playedReader = !string.IsNullOrEmpty(playedPath) && System.IO.File.Exists(playedPath) ? new M2dReader(playedPath) : null;
        try {
            var mapper = new TriggerMapper(dataReader, playedReader);
            mapper.Process();
            scripts = mapper.Results.ToList();
        } finally {
            playedReader?.Dispose();
        }
    }

    [Test]
    public void EveryScriptLoadsWithEveryActionAndCondition() {
        Assert.That(scripts!, Is.Not.Empty);
        var failures = new List<string>();
        foreach (TriggerMetadata script in scripts!) {
            int before = failures.Count;
            try {
                var document = new XmlDocument();
                document.LoadXml(script.Xml);
                TriggerCache.ParseTrigger(script.MapXBlock, script.Name, document, failures);
            } catch (Exception ex) {
                // A condition that drops the script has already said so.
                if (failures.Count == before) {
                    failures.Add($"{script.MapXBlock}/{script.Name}: {ex.GetType().Name} {ex.Message}");
                }
            }
        }
        Assert.That(failures, Is.Empty, $"{failures.Count} failures in {scripts.Count} scripts:\n" + string.Join("\n", failures.Take(40)));
    }
}
