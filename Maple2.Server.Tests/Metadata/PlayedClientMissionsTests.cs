using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Helpers;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Metadata;

// MS2_PLAYED_CLIENT_XML: which dungeon missions the played client's own mission table can build.
public class PlayedClientMissionsTests {
    private static XmlDocument Table(string rows) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{rows}</ms2>");
        return document;
    }

    // The filter the ingest passes: here a row with locale KR or feature Off is not available.
    private static bool Available(XmlElement row) => row.GetAttribute("locale") is "" or "NA" && row.GetAttribute("feature") != "Off";

    [Test]
    public void Buildable_IsTheAvailableRowsWithARegisteredType() {
        XmlDocument table = Table("""
            <DungeonMission id="1" type="PlayTime" />
            <DungeonMission id="2" type="LastHitNpc" locale="NA" />
            <DungeonMission id="3" type="PlayTime" locale="KR" />
            <DungeonMission id="4" type="PlayTime" feature="Off" />
            <DungeonMission id="5" type="" />
            <DungeonMission id="0" type="PlayTime" />
            <DungeonMission id="x" type="PlayTime" />
            <DungeonMission id="6" type="NoSuchClass" />
            <DungeonMission id="7" type="UseSp" />
            <Other id="8" type="PlayTime" />
            """);

        Assert.That(PlayedClientMissions.Buildable(table, Available).OrderBy(id => id), Is.EqualTo(new[] { 1, 2, 7 }));
    }

    // The client's table keeps the first available row of an id (std::map insert); a later row does not replace it.
    [Test]
    public void Buildable_TheFirstAvailableRowOfAnIdCounts() {
        XmlDocument table = Table("""
            <DungeonMission id="1" type="PlayTime" locale="KR" />
            <DungeonMission id="1" type="NoSuchClass" />
            <DungeonMission id="1" type="PlayTime" />
            <DungeonMission id="2" type="PlayTime" locale="KR" />
            <DungeonMission id="2" type="DeathCount" />
            """);

        Assert.That(PlayedClientMissions.Buildable(table, Available).OrderBy(id => id), Is.EqualTo(new[] { 2 }));
    }

    [Test]
    public void Buildable_AnEmptyTableBuildsNothing() {
        Assert.That(PlayedClientMissions.Buildable(Table(""), Available), Is.Empty);
    }

    // Every mission type the server ingests has a client class, so a mission of the server's own data is
    // never dropped for its type.
    [Test]
    public void EveryServerMissionTypeHasAClientClass() {
        foreach (string type in System.Enum.GetNames<Maple2.Model.Enum.DungeonMissionType>()) {
            Assert.That(PlayedClientMissions.ClientClasses, Does.Contain(type));
        }
    }

    [Test]
    public void Keep_DropsTheIdsTheClientCannotBuild() {
        var missions = new Dictionary<int, string> { [1] = "a", [2] = "b", [3] = "c" };
        Dictionary<int, string> kept = PlayedClientMissions.Keep(missions, new HashSet<int> { 1, 3, 9 });
        Assert.That(kept.Keys.OrderBy(id => id), Is.EqualTo(new[] { 1, 3 }));
        Assert.That(kept[3], Is.EqualTo("c"));
    }

    // A room of a newer played client names missions only that client's table has (23100003 of a 70 hard room): the
    // ingest adds them from the played table, the first available row of an id, with the values the row gives; ids
    // the server has, rows not available, a type the server does not run and one the client cannot build are left.
    [Test]
    public void ClientOnly_AddsThePlayedRowsTheServerLacks() {
        XmlDocument table = Table("""
            <DungeonMission id="23100003" feature="DungeonOpen70AH3" type="DeathCount" maxScore="150" applyCount="5" isPenaltyType="1" />
            <DungeonMission id="23100001" type="LastHitNpc" value1="23200083,23200085" maxScore="300" />
            <DungeonMission id="23100002" type="PlayTime" value1="420" value2="600" maxScore="200" locale="KR" />
            <DungeonMission id="23100002" type="PlayTime" value1="300" value2="480" maxScore="250" />
            <DungeonMission id="23100004" type="PlayTime" feature="Off" />
            <DungeonMission id="23100005" type="KillNpc" value1="1" />
            <DungeonMission id="23100006" type="NoSuchClass" />
            <DungeonMission id="20007001" type="PlayTime" value1="420" value2="480" maxScore="290" />
            """);

        Dictionary<int, DungeonMissionMetadata> added = DungeonMissionValues.ClientOnly(table, Available, new HashSet<int> { 20007001 })
            .ToDictionary(mission => mission.Id);

        Assert.That(added.Keys.OrderBy(id => id), Is.EqualTo(new[] { 23100001, 23100002, 23100003 }));
        Assert.Multiple(() => {
            Assert.That(added[23100003], Is.EqualTo(added[23100003] with {
                Type = DungeonMissionType.DeathCount, Value2 = 0, MaxScore = 150, ApplyCount = 5, IsPenaltyType = true,
            }));
            Assert.That(added[23100003].Value1, Is.Empty);
            Assert.That(added[23100001].Type, Is.EqualTo(DungeonMissionType.LastHitNpc));
            Assert.That(added[23100001].Value1, Is.EqualTo(new long[] { 23200083, 23200085 }));
            Assert.That(added[23100001].IsPenaltyType, Is.False);
            Assert.That(added[23100002].Value1, Is.EqualTo(new long[] { 300 }));
            Assert.That((added[23100002].Value2, added[23100002].MaxScore), Is.EqualTo((480L, (short) 250)));
        });
    }

    // A mission both tables have takes the played row's values, which the client scores and shows (KR 20007004: the
    // pack's maxScore 900 of applyCount 1, the played table's 960 of 6); a played type the server does not run
    // (KillNpc) keeps the server's row; a missing applyCount and an applyCount of 1 count as the same.
    [Test]
    public void Merge_SharedIdsTakeThePlayedValues() {
        XmlDocument table = Table("""
            <DungeonMission id="20007004" type="DeathCount" maxScore="960" applyCount="6" isPenaltyType="1" />
            <DungeonMission id="20007005" type="KillNpc" value1="1" maxScore="500" />
            <DungeonMission id="20007006" type="PlayTime" value1="300" value2="480" maxScore="250" />
            <DungeonMission id="23100003" type="DeathCount" maxScore="150" applyCount="5" />
            """);
        var missions = new Dictionary<int, DungeonMissionMetadata> {
            [20007004] = new(20007004, DungeonMissionType.DeathCount, [], 0, 900, 1, true),
            [20007005] = new(20007005, DungeonMissionType.PlayTime, [300], 480, 200, 0, false),
            [20007006] = new(20007006, DungeonMissionType.PlayTime, [300], 480, 250, 1, false),
        };
        DungeonMissionMetadata pack20007005 = missions[20007005];

        (int added, int changed) = DungeonMissionValues.Merge(missions, DungeonMissionValues.Rows(table, Available));

        Assert.Multiple(() => {
            Assert.That((added, changed), Is.EqualTo((1, 1)));
            Assert.That((missions[20007004].MaxScore, missions[20007004].ApplyCount), Is.EqualTo(((short) 960, (short) 6)));
            Assert.That(missions[20007005], Is.SameAs(pack20007005));
            Assert.That(missions[20007006].MaxScore, Is.EqualTo((short) 250));
            Assert.That(missions[23100003].MaxScore, Is.EqualTo((short) 150));
        });
    }
}
