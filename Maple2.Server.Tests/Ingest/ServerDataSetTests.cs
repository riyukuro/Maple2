using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;

namespace Maple2.Server.Tests.Ingest;

// ServerDataSet: the fork's server data set (files of a Server.m2d, pinned by a manifest), extracted to a directory and
// packed back for the ingest so every table read finds the same file with the same bytes.
public class ServerDataSetTests {
    private string root = "";

    [SetUp]
    public void SetUp() {
        root = Directory.CreateTempSubdirectory("ms2-server-data-").FullName;
    }

    [TearDown]
    public void TearDown() {
        Directory.Delete(root, true);
    }

    // A server pack in the KMS pack's shape: the KR copy before the NA copy, mixed-case names, files outside the set.
    // Not in name order: the set keeps the pack's order (a CN copy after the KR one: a read by "GameEvent.xml" finds KR).
    private static readonly (string Name, string Text)[] PackFiles = [
        ("table/Server/userStat_Mapping.xml", "<ms2>stat</ms2>"),
        ("AI/AI_DefaultSkill.xml", "<ai>default</ai>"),
        ("AI/AI_Alex_AnchorLizard.xml", "<ai>lizard</ai>"),
        ("table/Server/KR/GameEvent.xml", "<ms2><gameEvent gameEventID=\"2\" /></ms2>"),
        ("table/Server/NA/GameEvent.xml", "<ms2><gameEvent gameEventID=\"1\" /></ms2>"),
        ("table/Server/CN/GameEvent.xml", "<ms2><gameEvent gameEventID=\"3\" /></ms2>"),
        ("table/Server/OxQuiz.xml", "<ms2>en</ms2>"),
        ("table/Server/OxQuiz_KR.xml", "<ms2>kr</ms2>"),
    ];

    private static readonly string[] SetNames = [
        "table/Server/CN/GameEvent.xml", "AI/AI_DefaultSkill.xml", "table/Server/KR/GameEvent.xml", "table/Server/OxQuiz.xml",
        "AI/AI_Alex_AnchorLizard.xml", "table/Server/userStat_Mapping.xml",
    ];

    private string SourcePack() {
        var named = new List<PlayedClientOverlay.NamedFile>();
        foreach ((string name, string text) in PackFiles) {
            string path = Path.Combine(root, "src", name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
            named.Add(new PlayedClientOverlay.NamedFile(name, path));
        }
        string m2d = Path.Combine(root, "Server.m2d");
        PlayedClientOverlay.CreateInOrder(named, m2d);
        return m2d;
    }

    private static byte[] Bytes(M2dReader reader, string name) => reader.GetBytes(reader.GetEntry(name));

    [Test]
    public void Describe_PackOrder() {
        using var reader = new M2dReader(SourcePack());
        IReadOnlyList<ServerDataSet.Entry> manifest = ServerDataSet.Describe(reader, SetNames);
        Assert.Multiple(() => {
            Assert.That(manifest.Select(entry => entry.Name), Is.EqualTo(new[] {
                "table/Server/userStat_Mapping.xml", "AI/AI_DefaultSkill.xml", "AI/AI_Alex_AnchorLizard.xml", "table/Server/KR/GameEvent.xml",
                "table/Server/CN/GameEvent.xml", "table/Server/OxQuiz.xml",
            }));
            Assert.That(manifest[0].Bytes, Is.EqualTo("<ms2>stat</ms2>".Length));
            Assert.That(manifest[0].Sha256, Has.Length.EqualTo(64));
        });
        Assert.Throws<FileNotFoundException>(() => ServerDataSet.Describe(reader, ["table/Server/none.xml"]));
    }

    // Extracted and packed back, the set is the pack's files in its order with its names, and a read by name (the
    // parser's GetEntry: first name ending with it) finds the same bytes as in the server pack.
    [Test]
    public void ExtractPack_SameFilesSameReads() {
        string source = SourcePack();
        IReadOnlyList<ServerDataSet.Entry> manifest;
        string dir = Path.Combine(root, "set"), packed = Path.Combine(root, "out", "Server.m2d");
        using (var reader = new M2dReader(source)) {
            manifest = ServerDataSet.Describe(reader, SetNames);
            Assert.That(ServerDataSet.Extract(reader, manifest, dir), Is.EqualTo(6));
            // a second extract keeps the files that are there
            Assert.That(ServerDataSet.Extract(reader, manifest, dir), Is.EqualTo(0));
        }
        Assert.That(ServerDataSet.Verify(dir, manifest), Is.Empty);
        Directory.CreateDirectory(Path.GetDirectoryName(packed)!);
        Assert.That(ServerDataSet.Pack(dir, manifest, packed), Is.EqualTo(6));

        using var server = new M2dReader(source);
        using var set = new M2dReader(packed);
        Assert.Multiple(() => {
            Assert.That(set.Files.Select(file => file.Name), Is.EqualTo(manifest.Select(entry => entry.Name)));
            foreach (ServerDataSet.Entry entry in manifest) {
                Assert.That(Bytes(set, entry.Name), Is.EqualTo(Bytes(server, entry.Name)), entry.Name);
            }
            // suffix reads: the KR copy is first in both
            Assert.That(set.GetString(set.GetEntry("GameEvent.xml")), Is.EqualTo(server.GetString(server.GetEntry("GameEvent.xml"))));
            Assert.That(set.GetString(set.GetEntry("GameEvent.xml")), Does.Contain("gameEventID=\"2\""));
            Assert.That(set.GetString(set.GetEntry("OxQuiz.xml")), Is.EqualTo("<ms2>en</ms2>"));
        });
    }

    [Test]
    public void Verify_MissingChangedExtra() {
        string dir = Path.Combine(root, "set");
        IReadOnlyList<ServerDataSet.Entry> manifest;
        using (var reader = new M2dReader(SourcePack())) {
            manifest = ServerDataSet.Describe(reader, SetNames);
            ServerDataSet.Extract(reader, manifest, dir);
        }
        System.IO.File.Delete(Path.Combine(dir, "AI", "AI_DefaultSkill.xml"));
        System.IO.File.WriteAllText(Path.Combine(dir, "table", "Server", "OxQuiz.xml"), "<ms2>EN</ms2>");
        System.IO.File.WriteAllText(Path.Combine(dir, "table", "Server", "extra.xml"), "<ms2 />");
        IReadOnlyList<string> problems = ServerDataSet.Verify(dir, manifest);
        Assert.Multiple(() => {
            Assert.That(problems, Has.Count.EqualTo(3));
            Assert.That(problems, Has.Some.EqualTo("AI/AI_DefaultSkill.xml: missing"));
            Assert.That(problems, Has.Some.StartsWith("table/Server/OxQuiz.xml: sha256 "));
            Assert.That(problems, Has.Some.EqualTo("table/Server/extra.xml: not in the manifest"));
        });
        Assert.Throws<InvalidDataException>(() => ServerDataSet.Pack(dir, manifest, Path.Combine(root, "bad.m2d")));
        Assert.That(System.IO.File.Exists(Path.Combine(root, "bad.m2d")), Is.False);
    }

    // A file changed after Verify passed (between the check and the packing) is caught by the per-file check as it is
    // packed: the pack stops and no pack is left behind.
    [Test]
    public void Pack_FileChangedAfterVerify_Refused() {
        string dir = Path.Combine(root, "set"), packed = Path.Combine(root, "out", "Server.m2d");
        IReadOnlyList<ServerDataSet.Entry> manifest;
        using (var reader = new M2dReader(SourcePack())) {
            manifest = ServerDataSet.Describe(reader, SetNames);
            ServerDataSet.Extract(reader, manifest, dir);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(packed)!);
        var error = Assert.Throws<InvalidDataException>(() => ServerDataSet.Pack(dir, manifest, packed,
            set => System.IO.File.WriteAllText(Path.Combine(set, "table", "Server", "OxQuiz.xml"), "<ms2>EN</ms2>")));
        Assert.Multiple(() => {
            Assert.That(error!.Message, Does.Contain("table/Server/OxQuiz.xml changed while it was packed"));
            Assert.That(System.IO.File.Exists(packed), Is.False);
            Assert.That(System.IO.File.Exists(Path.ChangeExtension(packed, ".m2h")), Is.False);
        });
    }

    [Test]
    public void Extract_OtherPackOrChangedFile_Refused() {
        string dir = Path.Combine(root, "set");
        using var reader = new M2dReader(SourcePack());
        IReadOnlyList<ServerDataSet.Entry> manifest = ServerDataSet.Describe(reader, SetNames);
        // a pack whose file is not the manifest's
        List<ServerDataSet.Entry> other = manifest.Select((entry, i) => i == 1 ? entry with { Sha256 = new string('0', 64) } : entry).ToList();
        Assert.Throws<InvalidDataException>(() => ServerDataSet.Extract(reader, other, dir));
        // every file is checked before any is written: the first file, which is the manifest's, is not written either
        Assert.That(Directory.Exists(dir), Is.False);
        // a file already there that is not the manifest's is kept
        string ox = Path.Combine(dir, "table", "Server", "OxQuiz.xml");
        Directory.CreateDirectory(Path.GetDirectoryName(ox)!);
        System.IO.File.WriteAllText(ox, "mine");
        Assert.Throws<IOException>(() => ServerDataSet.Extract(reader, manifest, dir));
        Assert.That(System.IO.File.ReadAllText(ox), Is.EqualTo("mine"));
    }

    [Test]
    public void Manifest_TextRoundTripAndChecks() {
        using var reader = new M2dReader(SourcePack());
        IReadOnlyList<ServerDataSet.Entry> manifest = ServerDataSet.Describe(reader, SetNames);
        string path = Path.Combine(root, "manifest.tsv");
        System.IO.File.WriteAllText(path, ServerDataSet.ManifestText(manifest));
        Assert.That(ServerDataSet.ReadManifest(path), Is.EqualTo(manifest));

        System.IO.File.WriteAllText(path, ServerDataSet.ManifestText([manifest[0], manifest[0] with { Name = manifest[0].Name.ToUpperInvariant() }]));
        Assert.Throws<InvalidDataException>(() => ServerDataSet.ReadManifest(path));
        System.IO.File.WriteAllText(path, "AI/a.xml\t12\n");
        Assert.Throws<InvalidDataException>(() => ServerDataSet.ReadManifest(path));
    }

    // A manifest name is a path inside the set: a name that leaves it (.., rooted, backslash, empty) stops the read, and
    // the sha256 is lower-case hex. Describe takes the same names.
    [TestCase("../x.xml")]
    [TestCase("/x.xml")]
    [TestCase("AI/../../x.xml")]
    [TestCase("AI\\x.xml")]
    [TestCase("AI//x.xml")]
    [TestCase("./x.xml")]
    public void Manifest_NameOutsideTheSet_Refused(string name) {
        string path = Path.Combine(root, "manifest.tsv");
        System.IO.File.WriteAllText(path, $"{name}\t12\t{new string('a', 64)}\n");
        Assert.Throws<InvalidDataException>(() => ServerDataSet.ReadManifest(path));
        using var reader = new M2dReader(SourcePack());
        Assert.Throws<InvalidDataException>(() => ServerDataSet.Describe(reader, [name]));
        Assert.That(System.IO.File.Exists(Path.Combine(root, "x.xml")), Is.False);
    }

    [Test]
    public void Manifest_UpperCaseOrNonHexSha_Refused() {
        string path = Path.Combine(root, "manifest.tsv");
        System.IO.File.WriteAllText(path, $"AI/a.xml\t12\t{new string('A', 64)}\n");
        Assert.Throws<InvalidDataException>(() => ServerDataSet.ReadManifest(path));
        System.IO.File.WriteAllText(path, $"AI/a.xml\t12\t{new string('g', 64)}\n");
        Assert.Throws<InvalidDataException>(() => ServerDataSet.ReadManifest(path));
        System.IO.File.WriteAllText(path, $"AI/a.xml\t12\t{new string('a', 64)}\n");
        Assert.That(ServerDataSet.ReadManifest(path).Single().Name, Is.EqualTo("AI/a.xml"));
    }

    [Test]
    public void Dir_KrOnly() {
        Assert.Multiple(() => {
            Assert.That(ServerDataSet.Dir(null, "NA"), Is.Null);
            Assert.That(ServerDataSet.Dir("", "KR"), Is.Null);
            Assert.That(ServerDataSet.Dir(root, "KR"), Is.EqualTo(root));
            Assert.Throws<ArgumentException>(() => ServerDataSet.Dir(root, "NA"));
            Assert.Throws<DirectoryNotFoundException>(() => ServerDataSet.Dir(Path.Combine(root, "none"), "KR"));
        });
    }

    [Test]
    public void Command_ManifestExtractVerify() {
        string source = SourcePack();
        string names = Path.Combine(root, "names.txt"), manifest = Path.Combine(root, "manifest.tsv"), dir = Path.Combine(root, "set");
        System.IO.File.WriteAllLines(names, SetNames);
        var output = new StringWriter();
        Assert.Multiple(() => {
            Assert.That(ServerDataSet.Run(["manifest", source, names, manifest], output), Is.EqualTo(0));
            // never overwrites a manifest
            Assert.That(ServerDataSet.Run(["manifest", source, names, manifest], output), Is.EqualTo(1));
            Assert.That(ServerDataSet.Run(["extract", source, dir, manifest], output), Is.EqualTo(0));
            Assert.That(ServerDataSet.Run(["verify", dir, manifest], output), Is.EqualTo(0));
        });
        System.IO.File.WriteAllText(Path.Combine(dir, "AI", "AI_DefaultSkill.xml"), "<ai />");
        Assert.That(ServerDataSet.Run(["verify", dir, manifest], output), Is.EqualTo(1));
        Assert.That(ServerDataSet.Run([], output), Is.EqualTo(2));
    }

    // The manifest that ships with the ingest: the KMS set (AI files, the KR region copies, no NA copy, the KMS OX set).
    [Test]
    public void ShippedManifest_TheKmsSet() {
        IReadOnlyList<ServerDataSet.Entry> manifest = ServerDataSet.ReadManifest(ServerDataSet.ManifestPath);
        List<string> names = manifest.Select(entry => entry.Name).ToList();
        Assert.Multiple(() => {
            Assert.That(manifest, Has.Count.EqualTo(1754));
            Assert.That(names.Count(name => name.StartsWith("AI/")), Is.EqualTo(1683));
            Assert.That(names.Where(name => name.StartsWith("table/Server/KR/")), Has.Exactly(9).Items);
            Assert.That(names.Where(name => name.StartsWith("table/Server/NA/") || name.StartsWith("table/Server/CN/")), Is.Empty);
            Assert.That(names, Does.Contain("table/Server/KR/shop_beautySpecialHair.xml"));
            Assert.That(names, Does.Contain("table/Server/OxQuiz_KR.xml"));
            Assert.That(names, Does.Contain("table/Server/individualItemDrop_Final_Backup.xml"));
        });
    }
}

// Cite on the KMS data (MS2_DATA_FOLDER with Server.m2d, LOCALE=KR): the shipped manifest is that Server.m2d's files,
// and the set extracted from it and packed back reads every listed name to the same bytes as Server.m2d does.
[NonParallelizable]
public class ServerDataSetDataTests {
    [Test]
    public void ShippedManifest_IsTheKmsPacksSet() {
        string? folder = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(folder) || !System.IO.File.Exists(Path.Combine(folder, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data folder with Server.m2d");
        }
        if (Environment.GetEnvironmentVariable("LOCALE") != "KR") {
            Assert.Ignore("the set is the KMS server pack's (LOCALE=KR)");
        }
        string root = Directory.CreateTempSubdirectory("ms2-server-data-cite-").FullName;
        try {
            IReadOnlyList<ServerDataSet.Entry> manifest = ServerDataSet.ReadManifest(ServerDataSet.ManifestPath);
            string packed = Path.Combine(root, "Server.m2d");
            using (var server = new M2dReader(Path.Combine(folder!, "Server.m2d"))) {
                Assert.That(ServerDataSet.Describe(server, manifest.Select(entry => entry.Name)), Is.EqualTo(manifest));
                ServerDataSet.Extract(server, manifest, Path.Combine(root, "set"));
            }
            ServerDataSet.Pack(Path.Combine(root, "set"), manifest, packed);
            using var original = new M2dReader(Path.Combine(folder!, "Server.m2d"));
            using var set = new M2dReader(packed);
            var wrong = new List<string>();
            foreach (PackFileEntry file in set.Files) {
                PackFileEntry first = original.GetEntry(file.Name);
                if (first.Name != file.Name || !set.GetBytes(set.GetEntry(file.Name)).SequenceEqual(original.GetBytes(first))) {
                    wrong.Add(file.Name);
                }
            }
            Assert.That(wrong, Is.Empty);
        } finally {
            Directory.Delete(root, true);
        }
    }
}
