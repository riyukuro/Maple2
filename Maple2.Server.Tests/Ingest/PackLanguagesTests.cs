using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;

namespace Maple2.Server.Tests.Ingest;

// A LANGUAGE the packs do not have ended the import in "Sequence contains no matching element", after its first tables.
public class PackLanguagesTests {
    private static readonly string[] Names = ["itemname", "setitemname", "npcname", "mapname", "interactname", "stringfishname"];

    private string root = "";

    [SetUp]
    public void SetUp() {
        root = Directory.CreateTempSubdirectory("ms2-pack-languages-").FullName;
    }

    [TearDown]
    public void TearDown() {
        Directory.Delete(root, true);
    }

    private static IEnumerable<string> Folder(string language) => Names.Select(name => $"string/{language}/{name}.xml");

    [Test]
    public void AMissingLanguage_IsNamed_WithThoseThatAreThere() {
        string[] pack = [.. Folder("pt"), .. Folder("en"), .. Folder("de"), "string/es/itemname.xml", "string/es/mapname.xml", "table/setiteminfo.xml"];
        Assert.Multiple(() => {
            Assert.That(PackLanguages.DataProblem(pack, "Data/Xml.m2d", "en"), Is.Null);
            Assert.That(PackLanguages.DataProblem(pack, "Data/Xml.m2d", "kr"),
                Is.EqualTo("LANGUAGE is \"kr\", but Data/Xml.m2d does not have the names in that language, only in de, en and pt."));
            Assert.That(PackLanguages.DataProblem(pack, "Data/Xml.m2d", "es"), Does.StartWith("LANGUAGE is \"es\"").And.EndsWith("only in de, en and pt."),
                "a folder with a part of the files");
            Assert.That(PackLanguages.DataProblem(pack, "Data/Xml.m2d", ""), Is.Not.Null);
            Assert.That(PackLanguages.DataProblem(Folder("kr"), "Data/Xml.m2d", "en"), Does.EndWith("only in kr."));
            Assert.That(PackLanguages.DataProblem([], "Data/Xml.m2d", "en"), Does.EndWith("nor in any other."));
            Assert.That(PackLanguages.DataProblem(Folder("en").Select(name => name["string/".Length..]), "Data/Xml.m2d", "en"), Is.Null, "without string/");
        });
    }

    [Test]
    public void ThePlayedClient_NeedsItToo_FromItsPackOrTheOverlay() {
        string data = TestPacks.Create(root, "data", [.. Folder("en").Concat(Folder("kr")).Select(name => (name, "<ms2/>"))]);
        string played = TestPacks.Create(root, "played", ("string/kr/mapname.xml", "<ms2/>"));
        Assert.Multiple(() => {
            Assert.That(PackLanguages.Problem(data, null, [], "en"), Is.Null);
            Assert.That(PackLanguages.Problem(data, played, [], "kr"), Is.Null);
            Assert.That(PackLanguages.Problem(data, played, [], "en"), Does.Contain($"but {played} does not have").And.EndsWith("only in kr."));
            Assert.That(PackLanguages.Problem(data, played, ["string/en/mapname.xml"], "en"), Is.Null);
        });
    }

    [TestCase("EN", true)]
    [TestCase("fr", false)]
    public void TheSetupsCheck_SaysItBeforeTheImport(string language, bool good) {
        TestPacks.Create(root, "Xml", [("item/1/01/10100001.xml", "<ms2/>"), ("npc/11/11000001.xml", "<ms2/>"), ("skill/10/10000001.xml", "<ms2/>"),
            .. Folder("en").Select(name => (name, "<ms2/>"))]);
        foreach (string file in DataPack.AllFiles().Select(file => Path.Combine(root, file)).Where(file => !System.IO.File.Exists(file))) {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            System.IO.File.WriteAllText(file, "");
        }
        var settings = new Dictionary<string, string?> {
            ["LANGUAGE"] = language, ["LOCALE"] = "NA", ["MS2_DATA_FOLDER"] = root, ["MS2_PLAYED_CLIENT_XML"] = null, [PlayedClientOverlay.Option] = null,
        };
        Dictionary<string, string?> before = settings.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        var log = new StringWriter();
        int code;
        try {
            foreach ((string name, string? value) in settings) {
                Environment.SetEnvironmentVariable(name, value);
            }
            code = SetupCheck.Run(["data"], log);
        } finally {
            foreach ((string name, string? value) in before) {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
        Assert.That(code, Is.EqualTo(good ? SetupCheck.Good : SetupCheck.Wrong), log.ToString());
        Assert.That(log.ToString().Contains($"LANGUAGE is \"{language}\""), Is.Not.EqualTo(good), log.ToString());
    }

    // The real packs: every language that is let through can be read, and the usual one is let through.
    [Test]
    public void TheDataFoldersLanguages_CanBeRead() {
        string path = Path.Combine(Environment.GetEnvironmentVariable("MS2_DATA_FOLDER") ?? "", "Xml.m2d");
        if (!System.IO.File.Exists(path)) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data folder with Xml.m2d");
        }
        string? played = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(PackLanguages.Problem(path, string.IsNullOrEmpty(played) ? null : played, [], "en"), Is.Null);

        using var reader = new M2dReader(path);
        string[] entries = reader.Files.Select(file => file.Name).ToArray();
        string[] languages = entries.Select(name => name.Split('/')).Where(parts => parts is ["string", _, _]).Select(parts => parts[1]).Distinct()
            .Where(language => PackLanguages.DataProblem(entries, path, language) == null).ToArray();
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        TestContext.Out.WriteLine($"{locale}: {string.Join(", ", languages)}");
        Assert.That(languages, Does.Contain("en"));
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            Filter.Load(reader, locale, env);
            Assert.Multiple(() => {
                foreach (string language in languages) {
                    Assert.That(new ItemParser(reader, language).ItemNames(), Is.Not.Empty, language);
                    Assert.That(new NpcParser(reader, language).ParseNpcNames(), Is.Not.Empty, language);
                    Assert.That(new MapParser(reader, language).ParseMapNames(), Is.Not.Empty, language);
                }
            });
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
