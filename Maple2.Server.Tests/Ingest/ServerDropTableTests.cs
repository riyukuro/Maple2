using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.IO;

namespace Maple2.Server.Tests.Ingest;

// MS2_ORIGINAL_DROP_TABLE: the ingest reads the server pack's original (KMS) drop table instead of today's.
public class ServerDropTableTests {
    [TestCase(null, false)]
    [TestCase("", false)]
    [TestCase("0", false)]
    [TestCase("false", false)]
    [TestCase("1", true)]
    [TestCase("true", true)]
    [TestCase(" TRUE ", true)]
    public void UseOriginal_DefaultOff(string? value, bool expected) {
        Assert.That(ServerDropTable.UseOriginal(value), Is.EqualTo(expected));
    }

    // A typo stops the ingest instead of quietly reading today's table.
    [TestCase("yes")]
    [TestCase("2")]
    public void UseOriginal_OtherValueThrows(string value) {
        Assert.Throws<ArgumentException>(() => ServerDropTable.UseOriginal(value));
    }

    [Test]
    public void FileName_IsTheBackupOnlyWhenOn() {
        Assert.Multiple(() => {
            Assert.That(ServerDropTable.FileName(false), Is.EqualTo("table/Server/individualItemDrop_Final.xml"));
            Assert.That(ServerDropTable.FileName(true), Is.EqualTo("table/Server/individualItemDrop_Final_Backup.xml"));
        });
    }

    // Both files share one layout, so the read keeps the fields and the existing locale filter: a row for the
    // locale replaces the no-locale row with the same item id, and a row for another locale is left out.
    [Test]
    public void Read_KeepsFieldsAndLocaleFilter() {
        const string xml = """
            <ms2>
              <dropBox dropBoxID="10000" comment="c" probVer="1">
                <group dropGroupID="1" dropCount="1,2" dropCountProbability="70,30" smartDropRate="100">
                  <v itemID="20000001" minCount="1" maxCount="3" grade="1,2" gradeProbability="60,40" weight="500" />
                  <v itemID="20000002" minCount="2" maxCount="2" weight="100" />
                  <v itemID="20000002" minCount="5" maxCount="5" weight="100" locale="KR" />
                  <v itemID="20000003" minCount="1" maxCount="1" weight="100" locale="CN" />
                </group>
                <group dropGroupID="2" locale="CN" dropCount="1">
                  <v itemID="20000004" minCount="1" maxCount="1" weight="1" />
                </group>
              </dropBox>
              <dropBox dropBoxID="10001">
                <group dropGroupID="1" dropCount="1">
                  <v itemID="20000005" minCount="1" maxCount="1" weight="1" />
                </group>
              </dropBox>
            </ms2>
            """;
        string oldLocale = FeatureLocaleFilter.Locale;
        try {
            FeatureLocaleFilter.Locale = "KR";
            using XmlReader reader = XmlReader.Create(new StringReader(xml));
            var boxes = ServerDropTable.Read(reader).ToList();

            Assert.That(boxes.Select(box => box.Id), Is.EqualTo(new[] { 10000, 10001 }));
            var group = boxes[0].Box.group.Single();
            var rows = group.v.OrderBy(row => row.itemID).ToList();
            Assert.Multiple(() => {
                Assert.That(group.dropGroupID, Is.EqualTo(1));
                Assert.That(group.dropCount, Is.EqualTo(new[] { 1, 2 }));
                Assert.That(group.dropCountProbability, Is.EqualTo(new[] { 70, 30 }));
                Assert.That(group.smartDropRate, Is.EqualTo(100));
                Assert.That(rows.Select(row => row.itemID), Is.EqualTo(new[] { 20000001, 20000002 }));
                Assert.That((rows[0].minCount, rows[0].maxCount, rows[0].weight), Is.EqualTo((1, 3, 500)));
                Assert.That(rows[0].grade, Is.EqualTo(new short[] { 1, 2 }));
                Assert.That(rows[0].gradeProbability, Is.EqualTo(new[] { 60, 40 }));
                Assert.That((rows[1].minCount, rows[1].maxCount), Is.EqualTo((5, 5)));
                Assert.That(boxes[1].Box.group.Single().v.Single().itemID, Is.EqualTo(20000005));
            });
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
        }
    }

    private const string Today = """
        <ms2>
          <dropBox dropBoxID="330000001"><group dropGroupID="1"><v itemID="20000001" weight="1" /></group></dropBox>
          <dropBox dropBoxID="330000002"><group dropGroupID="1"><v itemID="20000002" weight="1" /></group></dropBox>
          <dropBox dropBoxID="920000001"><group dropGroupID="1"><v itemID="20000003" weight="1" /></group></dropBox>
          <dropBox dropBoxID="330000003"><group dropGroupID="1"><v itemID="20000004" weight="1" /></group></dropBox>
        </ms2>
        """;
    private const string Original = """
        <ms2>
          <dropBox dropBoxID="330000002"><group dropGroupID="2"><v itemID="20000012" weight="5" /></group></dropBox>
          <dropBox dropBoxID="330000001"><group dropGroupID="1"><v itemID="20000011" weight="7" /></group></dropBox>
          <dropBox dropBoxID="240000001"><group dropGroupID="1"><v itemID="20000015" weight="1" /></group></dropBox>
        </ms2>
        """;

    // Each box the original table has takes the original's box in today's place; a box only the original has is added;
    // a box the original lacks keeps today's rows and is counted by id family.
    [Test]
    public void OriginalBase_TakesTheOriginalsBoxElseTodays() {
        XmlDocument today = Document(Today), original = Document(Original);

        ServerDropTable.BaseCounts counts = ServerDropTable.OriginalBase(today, original);

        Assert.Multiple(() => {
            Assert.That(Items(today), Is.EqualTo(new[] {
                "330000001:1:20000011:7", "330000002:2:20000012:5", "920000001:1:20000003:1", "330000003:1:20000004:1", "240000001:1:20000015:1",
            }));
            Assert.That((counts.FromOriginal, counts.OriginalOnly, counts.KeptToday), Is.EqualTo((3, 1, 2)));
            Assert.That(counts.KeptByFamily, Is.EqualTo(new[] { ("33xxxxxxx", 1), ("92xxxxxxx", 1) }));
            Assert.That(Items(original), Has.Length.EqualTo(3), "the original table is left as it was");
        });
    }

    // A box id listed twice in either table has no single box to take (the reader keys boxes by id): the ingest stops
    // and neither table is changed.
    [TestCase(true)]
    [TestCase(false)]
    public void OriginalBase_RepeatedBoxId_Throws(bool inOriginal) {
        const string repeated = """<dropBox dropBoxID="330000001"><group dropGroupID="1"><v itemID="20000099" weight="1" /></group></dropBox></ms2>""";
        XmlDocument today = Document(inOriginal ? Today : Today.Replace("</ms2>", repeated)),
            original = Document(inOriginal ? Original.Replace("</ms2>", repeated) : Original);
        string before = today.OuterXml;

        var error = Assert.Throws<InvalidDataException>(() => ServerDropTable.OriginalBase(today, original));

        Assert.Multiple(() => {
            Assert.That(error!.Message, Does.Contain("330000001").And.Contain(inOriginal ? ServerDropTable.OriginalFile : ServerDropTable.TodayFile));
            Assert.That(today.OuterXml, Is.EqualTo(before));
        });
    }

    // The switch is on the played path only (a client table given) and only when today's table is read: without the
    // played client (an NA ingest) and with MS2_ORIGINAL_DROP_TABLE=1 the read is as before.
    [Test]
    public void Read_SwitchesTheBaseOnThePlayedPathOnly() {
        string root = Directory.CreateTempSubdirectory("ms2-drop-base-").FullName;
        string oldLocale = FeatureLocaleFilter.Locale;
        try {
            FeatureLocaleFilter.Locale = "KR";
            var named = new List<PlayedClientOverlay.NamedFile>();
            foreach ((string name, string text) in new[] { (ServerDropTable.TodayFile, Today), (ServerDropTable.OriginalFile, Original) }) {
                string path = Path.Combine(root, Path.GetFileName(name));
                System.IO.File.WriteAllText(path, text);
                named.Add(new PlayedClientOverlay.NamedFile(name, path));
            }
            string m2d = Path.Combine(root, "Server.m2d");
            PlayedClientOverlay.CreateInOrder(named, m2d);
            using var reader = new M2dReader(m2d);

            var played = ServerDropTable.Read(reader, ServerDropTable.TodayFile, Document("<ms2 />"), out _, out _, out ServerDropTable.BaseCounts? drops).ToList();
            var plain = ServerDropTable.Read(reader, ServerDropTable.TodayFile, null, out _, out _, out ServerDropTable.BaseCounts? plainDrops).ToList();
            var originalOnly = ServerDropTable.Read(reader, ServerDropTable.OriginalFile, Document("<ms2 />"), out _, out _, out ServerDropTable.BaseCounts? originalDrops).ToList();

            Assert.Multiple(() => {
                Assert.That(played.Select(box => box.Box.group.Single().v.Single().itemID),
                    Is.EqualTo(new[] { 20000011, 20000012, 20000003, 20000004, 20000015 }));
                Assert.That(drops?.FromOriginal, Is.EqualTo(3));
                Assert.That(plain.Select(box => box.Box.group.Single().v.Single().itemID), Is.EqualTo(new[] { 20000001, 20000002, 20000003, 20000004 }));
                Assert.That(plainDrops, Is.Null);
                Assert.That(originalOnly.Select(box => box.Id), Is.EqualTo(new[] { 330000002, 330000001, 240000001 }));
                Assert.That(originalDrops, Is.Null);
            });
        } finally {
            FeatureLocaleFilter.Locale = oldLocale;
            Directory.Delete(root, true);
        }
    }

    private static XmlDocument Document(string xml) {
        var document = new XmlDocument();
        document.LoadXml(xml);
        return document;
    }

    // Every row as box:group:item:weight, in document order.
    private static string[] Items(XmlDocument document) {
        return document.DocumentElement!.ChildNodes.OfType<XmlElement>()
            .SelectMany(box => box.ChildNodes.OfType<XmlElement>().SelectMany(group => group.ChildNodes.OfType<XmlElement>().Select(row =>
                $"{box.GetAttribute("dropBoxID")}:{group.GetAttribute("dropGroupID")}:{row.GetAttribute("itemID")}:{row.GetAttribute("weight")}")))
            .ToArray();
    }
}
