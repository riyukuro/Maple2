using System;
using System.IO;
using Maple2.File.Ingest.Helpers;
using Maple2.Tools;

namespace Maple2.Server.Tests.Ingest;

// The Xml.m2d of MS2_DATA_FOLDER must be the data pack's. An owner who took only Server.m2d and Server.m2h of the pack
// kept the Korean client's own Xml.m2d: the ingest had filled a part of its tables when a mapper ended in a null reference.
public class DataPackXmlTests {
    private string root = "";

    [SetUp]
    public void SetUp() {
        root = Directory.CreateTempSubdirectory("ms2-data-pack-xml-").FullName;
    }

    [TearDown]
    public void TearDown() {
        Directory.Delete(root, true);
    }

    [Test]
    public void AClientsOwnXml_IsRefused_WithWhatToDo() {
        string client = TestPacks.Create(root, "client", ("itemdata/101.xml", "<ms2/>"), ("npcdata/11.xml", "<ms2/>"),
            ("skilldata/10.xml", "<ms2/>"), ("additionaleffect/10000000.xml", "<ms2/>"));

        string? problem = DataPack.XmlProblem(client);
        Assert.That(problem, Is.Not.Null);
        Assert.Multiple(() => {
            Assert.That(problem, Does.StartWith(client));
            foreach (string file in DataPack.Files) {
                Assert.That(problem, Does.Contain(file));
            }
            Assert.That(problem, Does.Contain(DataPack.Url));
            Assert.That(problem, Does.Contain("MS2_PLAYED_CLIENT_XML"));
            Assert.That(problem, Does.Contain("MS2_DOCKER_DATA_FOLDER"), "the setting of a docker owner");
        });
    }

    // Xml.m2d copied without its header file ended in the reader's exception.
    [Test]
    public void AMissingHeaderFile_IsNamed() {
        string pack = TestPacks.Create(root, "pack", ("item/1/01/10100001.xml", "<ms2/>"));
        string header = Path.ChangeExtension(pack, ".m2h");
        System.IO.File.Delete(header);

        Assert.That(DataPack.XmlProblem(pack), Does.Contain(header).And.Contain(DataPack.Url));
    }

    [Test]
    public void ThePacksXml_Passes_AndIsClosedAgain() {
        string pack = TestPacks.Create(root, "pack", ("item/1/01/10100001.xml", "<ms2/>"), ("npc/11/11000001.xml", "<ms2/>"),
            ("skill/10/10000001.xml", "<ms2/>"), ("additionaleffect/10000000.xml", "<ms2/>"));

        Assert.That(DataPack.XmlProblem(pack), Is.Null);
        using FileStream alone = System.IO.File.Open(pack, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.That(alone.Length, Is.GreaterThan(0));
    }

    // The words a server owner meets are the ones the README explains.
    [TestCase("is not the data pack's Xml.m2d but a client's own")]
    public void TheReadme_HasTheMessage(string words) {
        Assert.That(DataPack.XmlProblem(["itemdata/101.xml"], "Xml.m2d"), Does.Contain(words));
        Assert.That(System.IO.File.ReadAllText(Path.Combine(Paths.SOLUTION_DIR, "README.md")), Does.Contain(words));
    }
}
