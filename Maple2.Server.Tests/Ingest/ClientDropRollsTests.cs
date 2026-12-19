using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using IndividualItemDrop = Maple2.File.Parser.Xml.Table.Server.IndividualItemDrop;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Server.Tests.Ingest;

// ClientDropRolls: a drop box's groups, items and result columns from the played client's table, the roll columns
// from the original KMS server table's group with the client group's items, else today's.
[NonParallelizable]
public class ClientDropRollsTests {
    private string oldLocale = "";

    [SetUp]
    public void SetLocale() {
        oldLocale = FeatureLocaleFilter.Locale;
        FeatureLocaleFilter.Locale = "KR";
    }

    [TearDown]
    public void RestoreLocale() {
        FeatureLocaleFilter.Locale = oldLocale;
    }

    // Today's table: box 1 with later items and other group ids, box 2 only here, box 3 the client has other items for,
    // box 4 with one group.
    private const string Today = """
        <ms2>
          <dropBox dropBoxID="1" comment="today box">
            <group dropGroupID="1" dropCount="1"><v itemID="100" weight="5" /><v itemID="101" weight="5" /><v itemID="900" weight="90" /></group>
            <group dropGroupID="2"><v itemID="901" weight="1" /></group>
          </dropBox>
          <dropBox dropBoxID="2"><group dropGroupID="7" smartDropRate="40"><v itemID="200" weight="3" properJobWeight="60" locale="KR" /><v itemID="200" weight="3" locale="NA" /></group></dropBox>
          <dropBox dropBoxID="3"><group dropGroupID="1"><v itemID="300" weight="8" /></group></dropBox>
          <dropBox dropBoxID="4"><group dropGroupID="1"><v itemID="400" weight="2" /></group></dropBox>
        </ms2>
        """;

    // The original KMS table: box 1's group 3 holds the client's group 1, box 5 only here; box 6 repeats an item.
    private const string Original = """
        <ms2>
          <dropBox dropBoxID="1">
            <group dropGroupID="3" dropCount="1,2" dropCountProbability="70,30" smartDropRate="100">
              <v itemID="100" weight="10" isAnnounce="1" grade="2" /><v itemID="101" weight="20" minCount="9" maxCount="9" /><v itemID="102" weight="30" />
            </group>
          </dropBox>
          <dropBox dropBoxID="5"><group dropGroupID="1"><v itemID="500" weight="4" /></group></dropBox>
          <dropBox dropBoxID="6"><group dropGroupID="1"><v itemID="600" weight="10" /><v itemID="600" weight="20" /></group></dropBox>
        </ms2>
        """;

    private const string Client = """
        <ms2>
          <dropBox dropBoxID="1">
            <group dropGroupID="1" smartDropRate="1"><v itemID="100" minCount="2" uiItemRank="3" /><v itemID="101" weight="999" /></group>
          </dropBox>
          <dropBox dropBoxID="2"><group dropGroupID="2"><v itemID="200" showTooltip="2" /></group></dropBox>
          <dropBox dropBoxID="3"><group dropGroupID="1"><v itemID="301" /></group></dropBox>
          <dropBox dropBoxID="4"><group dropGroupID="1"><v itemID="400" /></group><group dropGroupID="1"><v itemID="400" /></group></dropBox>
          <dropBox dropBoxID="5" locale="CN"><group dropGroupID="1"><v itemID="500" itemID2="501" /></group></dropBox>
          <dropBox dropBoxID="6"><group dropGroupID="1"><v itemID="600" minCount="1" /><v itemID="600" minCount="5" /></group></dropBox>
        </ms2>
        """;

    private static XmlDocument Doc(string xml) {
        var doc = new XmlDocument();
        doc.LoadXml(xml);
        return doc;
    }

    private static Dictionary<int, IndividualItemDrop> Read(out ClientDropRolls.Counts counts) {
        XmlDocument server = Doc(Today);
        var pick = new ClientTables.RowPick("KR", _ => true, _ => 0);
        ClientTables.IndividualDropBoxTable.Result client = ClientTables.IndividualDropBoxTable.Read(XElement.Parse(Client), pick);
        counts = ClientDropRolls.Switch(server, Doc(Original), Doc(Today), client, ClientListedRows.Available);
        return ServerDropTable.Read(new XmlNodeReader(server)).ToDictionary(box => box.Id, box => box.Box);
    }

    // The client's group and rows, the original group's roll columns; today's later items and group 2 are gone.
    [Test]
    public void ClientGroup_TakesTheOriginalGroupsRolls() {
        Dictionary<int, IndividualItemDrop> boxes = Read(out ClientDropRolls.Counts counts);
        IndividualItemDrop box = boxes[1];
        IndividualItemDrop.Group group = box.group.Single();
        Assert.Multiple(() => {
            Assert.That(box.comment, Is.EqualTo("today box"));
            Assert.That(group.dropGroupID, Is.EqualTo(1));
            Assert.That(group.dropCount, Is.EqualTo(new[] { 1, 2 }));
            Assert.That(group.dropCountProbability, Is.EqualTo(new[] { 70, 30 }));
            Assert.That(group.smartDropRate, Is.EqualTo(100));
            Assert.That(group.v.Select(v => (v.itemID, v.minCount, v.maxCount, v.weight)), Is.EqualTo(new[] { (100, 2, 2, 10), (101, 1, 1, 20) }));
            Assert.That(group.v[0].uiItemRank, Is.EqualTo(3));
            Assert.That(group.v[0].isAnnounce, Is.True);
            Assert.That(group.v[0].grade, Is.EqualTo(new short[] { 2 }));
            Assert.That(counts.GroupsFromOriginal, Is.EqualTo(3));
        });
    }

    // A group the original table does not have takes today's available rows.
    [Test]
    public void GroupOnlyInToday_TakesTodaysRolls() {
        IndividualItemDrop.Group group = Read(out ClientDropRolls.Counts counts)[2].group.Single();
        Assert.Multiple(() => {
            Assert.That((group.dropGroupID, group.smartDropRate), Is.EqualTo((2, 40)));
            Assert.That(group.v.Select(v => (v.itemID, v.weight, v.properJobWeight, v.showTooltip)), Is.EqualTo(new[] { (200, 3, 60, 2) }));
            Assert.That(counts.GroupsFromToday, Is.EqualTo(1));
        });
    }

    // No server group with the client group's items: the box stays as it was, and so does one whose client groups
    // repeat a group id.
    [Test]
    public void NoRollData_OrRepeatedGroupIds_KeepTheServerBox() {
        Dictionary<int, IndividualItemDrop> boxes = Read(out ClientDropRolls.Counts counts);
        Assert.Multiple(() => {
            Assert.That(boxes[3].group.Single().v.Single().itemID, Is.EqualTo(300));
            Assert.That(boxes[4].group.Single().v.Single().weight, Is.EqualTo(2));
            Assert.That((counts.NoRollData, counts.GroupsWithoutRolls, counts.RepeatedGroupIds), Is.EqualTo((1, 1, 1)));
        });
    }

    // A box today's table lacks is added from the client and the original; the box's own locale is not tested.
    [Test]
    public void BoxOnlyInTheOriginal_IsAdded() {
        Dictionary<int, IndividualItemDrop> boxes = Read(out ClientDropRolls.Counts counts);
        Assert.Multiple(() => {
            Assert.That(boxes[5].group.Single().v.Select(v => (v.itemID, v.itemID2, v.weight)), Is.EqualTo(new[] { (500, 501, 4) }));
            // The n-th client row of an item takes the n-th server row of it; the server's table reader then keeps one
            // row per item of a group, the last.
            Assert.That(boxes[6].group.Single().v.Select(v => (v.minCount, v.weight)), Is.EqualTo(new[] { (5, 20) }));
            Assert.That((counts.Switched, counts.Added), Is.EqualTo((2, 2)));
        });
    }
}
