using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Metadata;

// MS2_PLAYED_CLIENT_XML: the season rank rewards of the played client's table/dungeonrankreward.xml, the rows its room
// window shows. Ids and items here are made up.
public class DungeonRankRewardsTests {
    private static XmlDocument Table(string rows) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{rows}</ms2>");
        return document;
    }

    // Here a row with locale CN is not available; of two rows of an id the later one is picked.
    private static bool Available(XmlElement row) => row.GetAttribute("locale") != "CN";
    private static XmlElement Later(XmlElement kept, XmlElement row) => row;

    // A room's seasonRankRewardID that only the played client's table has (10030 of a newer client's room) is read with
    // its ranks; the pack had no row, so the server gave no season rank reward for that room.
    [Test]
    public void Read_TakesTheRowsTheClientLoads() {
        XmlDocument table = Table("""
            <DungeonRankReward rewardID="10030">
                <v rank="2" itemID="502" systemMailID="602" />
                <v rank="1" itemID="501" systemMailID="601" />
                <v rank="2" itemID="503" systemMailID="603" />
            </DungeonRankReward>
            <DungeonRankReward rewardID="10031" locale="CN"><v rank="1" itemID="1" systemMailID="1" /></DungeonRankReward>
            <DungeonRankReward rewardID="10032"><v rank="1" itemID="700" systemMailID="1" /></DungeonRankReward>
            <DungeonRankReward rewardID="10032"><v rank="1" itemID="701" systemMailID="2" /></DungeonRankReward>
            <DungeonRankReward rewardID="10033"><v rank="1" itemID="800" systemMailID="1" /><v rank="6" itemID="801" systemMailID="1" /></DungeonRankReward>
            <DungeonRankReward rewardID="0"><v rank="1" itemID="900" systemMailID="1" /></DungeonRankReward>
            """);

        var rewards = DungeonRankRewards.Read(table, Available, Later);

        Assert.That(rewards.Keys.OrderBy(id => id), Is.EqualTo(new[] { 10030, 10032 }));
        Assert.That(rewards[10030].Items, Is.EqualTo(new[] {
            new DungeonRankRewardTable.Entry.Item(1, 501, 601),
            new DungeonRankRewardTable.Entry.Item(2, 503, 603),
        }));
        Assert.That(rewards[10032].Items.Single().ItemId, Is.EqualTo(701));
    }

    [Test]
    public void Read_AnEmptyTableHasNoRows() {
        Assert.That(DungeonRankRewards.Read(Table(""), Available, Later), Is.Empty);
    }
}
