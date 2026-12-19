using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Server.Tests.Ingest;

// ClientTableFiles: which file a client table is read from and how its rows are picked.
[NonParallelizable]
public class ClientTableFilesTests {
    private string oldLocale = "";
    private Dictionary<string, int> oldFeatures = new();
    private string root = "";

    [SetUp]
    public void SetUp() {
        oldLocale = FeatureLocaleFilter.Locale;
        oldFeatures = FeatureLocaleFilter.Features;
        FeatureLocaleFilter.Locale = "KR";
        root = Directory.CreateTempSubdirectory("ms2-client-table-files-").FullName;
    }

    [TearDown]
    public void TearDown() {
        FeatureLocaleFilter.Locale = oldLocale;
        FeatureLocaleFilter.Features = oldFeatures;
        Directory.Delete(root, true);
    }

    private static string Row(string name) => $"<ms2><row name=\"{name}\" /></ms2>";

    private static string? Name(XElement? table) => (string?) table?.Element("row")?.Attribute("name");

    [Test]
    public void Root_TakesThePlayedClientsRegionFile_ThenItsOwn_ThenThePacks() {
        using var pack = new M2dReader(TestPacks.Create(root, "data", ("table/a.xml", Row("pack a")), ("table/b.xml", Row("pack b")),
            ("table/c.xml", Row("pack c")), ("table/kr/c.xml", Row("pack kr c"))));
        using var played = new M2dReader(TestPacks.Create(root, "played", ("table/a.xml", Row("played a")), ("table/kr/a.xml", Row("played kr a")),
            ("table/b.xml", Row("played b"))));
        PackTables.Load(pack, "KR");
        Assert.Multiple(() => {
            Assert.That(Name(ClientTableFiles.Root(played, pack, "a.xml")), Is.EqualTo("played kr a"));
            Assert.That(Name(ClientTableFiles.Root(played, pack, "b.xml")), Is.EqualTo("played b"));
            Assert.That(Name(ClientTableFiles.Root(played, pack, "c.xml")), Is.EqualTo("pack kr c"));
            Assert.That(Name(ClientTableFiles.Root(null, pack, "a.xml")), Is.EqualTo("pack a"), "no played client: the pack's file");
            Assert.That(ClientTableFiles.Root(played, null, "c.xml"), Is.Null, "no pack: the played client's file only");
            Assert.That(ClientTableFiles.Root(played, pack, "d.xml"), Is.Null);
        });
    }

    [Test]
    public void Root_OfAnotherRootElement_IsNull() {
        using var pack = new M2dReader(TestPacks.Create(root, "data", ("table/a.xml", "<other><row name=\"x\" /></other>")));
        Assert.That(ClientTableFiles.Root(null, pack, "a.xml"), Is.Null);
    }

    // The ingest's locale and feature levels: a row of another locale or of a feature that is off is not available;
    // of two rows of one key the higher feature level wins.
    [Test]
    public void RowPick_UsesTheIngestsLocaleAndFeatureLevels() {
        FeatureLocaleFilter.Features = new Dictionary<string, int> { ["Low"] = 1, ["High"] = 5 };
        ClientTables.RowPick pick = ClientTableFiles.RowPick();
        XElement table = XElement.Parse("""
            <ms2>
              <row id="1" name="kr" locale="KR" /><row id="2" name="na" locale="NA" /><row id="3" name="off" feature="Off" />
              <row id="4" name="high" feature="High" /><row id="4" name="low" feature="Low" />
            </ms2>
            """);
        Assert.That(pick.Collect(table, "row", "id").Select(row => (string) row.Attribute("name")!), Is.EqualTo(new[] { "kr", "high" }));
    }
}

// Writes files into a pack (an .m2d with its index) under a test's folder; returns the pack's path.
internal static class TestPacks {
    public static string Create(string root, string name, params (string Path, string Xml)[] files) {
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
}

// The data a table cite reads: MS2_DATA_FOLDER (the data folder, with Xml.m2d and Server.m2d) and MS2_PLAYED_CLIENT_XML
// (the played client's Xml.m2d), with the ingest's filter set as Program.cs sets it (the data folder's feature tables,
// then the played client's) and PackTables loaded. Open() calls Assert.Ignore without them, so CI runs no cite; Dispose
// puts the feature levels back.
internal sealed class PlayedClientData : IDisposable {
    public string Locale { get; }
    public M2dReader Xml { get; }
    public M2dReader Server { get; }
    public M2dReader Played { get; }
    private readonly Dictionary<string, int> features;

    private PlayedClientData(string locale, M2dReader xml, M2dReader server, M2dReader played, Dictionary<string, int> features) {
        Locale = locale;
        Xml = xml;
        Server = server;
        Played = played;
        this.features = features;
    }

    public static PlayedClientData Open() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data folder with Xml.m2d and Server.m2d");
        }
        if (string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set to the played client's Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
        var played = new M2dReader(playedPath!);
        Filter.Load(xml, locale, env);
        FeatureLevels.Apply();
        if (FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
            FeatureLocaleFilter.Features = enabled;
        }
        PackTables.Load(xml, locale);
        return new PlayedClientData(locale, xml, server, played, features);
    }

    public void Dispose() {
        FeatureLocaleFilter.Features = features;
        Xml.Dispose();
        Server.Dispose();
        Played.Dispose();
    }
}

// The cite scaffold against the played client's data: a table the played client has in its region folder is read from
// there.
[NonParallelizable]
public class ClientTableFilesPlayedDataTests {
    [Test]
    public void Root_ReadsThePlayedClientsRegionCopy() {
        using PlayedClientData data = PlayedClientData.Open();
        string prefix = $"table/{data.Locale.ToLowerInvariant()}/";
        List<string> regional = data.Played.Files.Select(file => file.Name).Where(name => name.StartsWith(prefix) && name.EndsWith(".xml")).ToList();
        Assert.That(regional, Is.Not.Empty, $"the played client has no {prefix} tables");
        foreach (string file in regional.Take(20)) {
            XElement? read = ClientTableFiles.Root(data.Played, data.Xml, file[prefix.Length..]);
            string text = data.Played.GetString(data.Played.Files.First(entry => entry.Name == file));
            XElement? expected = ClientTables.RowPick.Ms2Root(text);
            Assert.That(read?.ToString(), Is.EqualTo(expected?.ToString()), file);
        }
    }
}
