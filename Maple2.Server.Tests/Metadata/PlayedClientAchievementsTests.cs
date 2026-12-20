using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using ClientTables = Ms2.Formats.Tables;

namespace Maple2.Server.Tests.Metadata;

// MS2_PLAYED_CLIENT_XML: trophies the played client holds locked are marked and do not count.
public class PlayedClientAchievementsTests {
    private static XmlDocument File(string rows) {
        var document = new XmlDocument();
        document.LoadXml($"<ms2>{rows}</ms2>");
        return document;
    }

    private static bool Available(XmlElement node) => node.GetAttribute("feature") != "Off";

    [Test]
    public void LockedIds_AreTheTrophiesWithOnlyLockedRows() {
        XmlDocument first = File("""<achieves id="100" locking="1" />""");
        XmlDocument second = File("""<achieves id="101" />""");
        XmlDocument third = File("""<achieves id="102" locking="" />""");
        XmlDocument fourth = File("""<achieves id="103" locking="1" /><achieves id="103" feature="Later" />""");
        XmlDocument fifth = File("""<achieves id="104" locking="1" /><achieves id="104" feature="Off" />""");
        XmlDocument sixth = File("""<achieves id="105" locking="1" feature="Off" />""");

        Assert.That(PlayedClientAchievements.LockedIds([first, second, third, fourth, fifth, sixth], Available).OrderBy(id => id),
            Is.EqualTo(new[] { 100, 104 }));
    }

    // The played client's flag stands alone for a trophy that client has: a data folder lock does not hold a trophy
    // the played client shows open, and the data folder's flag is used only where the played client has no row.
    [Test]
    public void Locked_IsThePlayedClientsFlagWhenItHasTheTrophy() {
        XmlDocument file = File("""<achieves id="100" locking="1" /><achieves id="101" /><achieves id="105" locking="1" feature="Off" />""");
        Dictionary<int, bool> states = PlayedClientAchievements.LockStates([file], Available);

        Assert.Multiple(() => {
            Assert.That(states, Is.EquivalentTo(new Dictionary<int, bool> { [100] = true, [101] = false }));
            Assert.That(PlayedClientAchievements.Locked(100, false, states), Is.True);
            Assert.That(PlayedClientAchievements.Locked(101, true, states), Is.False);
            Assert.That(PlayedClientAchievements.Locked(105, true, states), Is.True);
            Assert.That(PlayedClientAchievements.Locked(105, false, states), Is.False);
            Assert.That(PlayedClientAchievements.Locked(100, true, new Dictionary<int, bool>()), Is.True);
            Assert.That(PlayedClientAchievements.Locked(100, false, new Dictionary<int, bool>()), Is.False);
        });
    }

    [Test]
    public void IsLocked_IsANonZeroNumber() {
        Assert.Multiple(() => {
            Assert.That(PlayedClientAchievements.IsLocked("1"), Is.True);
            Assert.That(PlayedClientAchievements.IsLocked("0"), Is.False);
            Assert.That(PlayedClientAchievements.IsLocked(""), Is.False);
        });
    }

    [Test]
    public void IsAchieveFile_IsTheAchieveFolder() {
        Assert.Multiple(() => {
            Assert.That(PlayedClientAchievements.IsAchieveFile("achieve/22200455.xml"), Is.True);
            Assert.That(PlayedClientAchievements.IsAchieveFile("Achieve/22200455.xml"), Is.True);
            Assert.That(PlayedClientAchievements.IsAchieveFile("table/achieve.xml"), Is.False);
        });
    }

    private static readonly ClientTables.RowPick Pick = new("KR", feature => feature != "Off", _ => 0);

    private static AchievementMetadata Trophy(int id, string name, ConditionType type = ConditionType.talk_in, int code = 1) {
        return new AchievementMetadata(id, name, false, AchievementCategory.Adventure, [], new Dictionary<int, AchievementMetadataGrade> {
            [1] = new(1, new ConditionMetadata(type, 1, new ConditionMetadata.Parameters(Integers: [code]), null), null),
        });
    }

    // The ingest takes the played client's trophy where both have the id (KR Live 22200019: the pack counts talks to npc
    // 11000327, the client the items handed in), drops a trophy only the pack has (KR Live 92000143, a CN row), and adds
    // the ones only the played client has (KR Live 21300105).
    [Test]
    public void PlayedRowsWin_TakesThePlayedTrophies() {
        AchievementMetadata[] pack = [Trophy(22200019, "pack", ConditionType.talk_in, 11000327), Trophy(92000143, "pack"), Trophy(21100001, "same")];
        AchievementMetadata[] played = [Trophy(22200019, "played", ConditionType.item_collect_script_function, 30000181), Trophy(21100001, "same"),
            Trophy(21300105, "played")];
        var counts = new AchievementMapper.PlayedCounts();

        List<AchievementMetadata> trophies = AchievementMapper.PlayedRowsWin(pack, played, counts).ToList();

        Assert.Multiple(() => {
            Assert.That(trophies.Select(trophy => (trophy.Id, trophy.Name)),
                Is.EqualTo(new[] { (22200019, "played"), (21100001, "same"), (21300105, "played") }));
            Assert.That(trophies[0].Grades[1].Condition.Type, Is.EqualTo(ConditionType.item_collect_script_function));
            Assert.That((counts.Same, counts.Conditions, counts.Added, counts.Dropped), Is.EqualTo((1, 1, 1, 1)));
            Assert.That(counts.DroppedIds, Is.EqualTo(new[] { 92000143 }));
        });
    }

    // An id the played client has twice is its last row, as the client's load keeps it (s_mapData.SetAt,
    // achievedata.cpp:972), taken once and counted (KR r124 has none).
    [Test]
    public void PlayedRowsWin_TakesTheLastRowOfAnId() {
        AchievementMetadata[] pack = [Trophy(22200019, "pack")];
        AchievementMetadata[] played = [Trophy(21300105, "first"), Trophy(22200019, "early"), Trophy(21300105, "last"), Trophy(22200019, "late")];
        var counts = new AchievementMapper.PlayedCounts();

        List<AchievementMetadata> trophies = AchievementMapper.PlayedRowsWin(pack, played, counts).ToList();

        Assert.Multiple(() => {
            Assert.That(trophies.Select(trophy => (trophy.Id, trophy.Name)), Is.EqualTo(new[] { (22200019, "late"), (21300105, "last") }));
            Assert.That((counts.Added, counts.Duplicates), Is.EqualTo((1, 2)));
        });
    }

    // Each grade as CAchieveData::Load reads it (achievedata.cpp:876-975, conditionutil.cpp:322-345).
    [Test]
    public void PlayedTrophies_ReadAsTheClientReadsThem() {
        string first = """
            <ms2>
              <achieves id="22200019" account="1" categoryTag="adventure,friendship,social">
                <grade value="1"><condition type="item_collect_script_function" code="30000181" value="1" /><reward type="item" code="20000001" value="1" /></grade>
                <grade value="2"><condition type="talk_in" code="0" target="0" value="0" partyCount="2" /><reward type="SKILLPOINT" value="1" subJobLevel="1" rank="3" /></grade>
                <grade value="2"><condition type="talk_in" code="11000327, 11000328" value="5" /><reward type="nothing" value="1" /></grade>
              </achieves>
              <achieves id="5" />
              <achieves id="21300105" feature="Off" />
            </ms2>
            """;
        string second = """
            <ms2>
              <achieves id="21300106"><grade value="1"><condition type="Talk_in" value="1" /></grade></achieves>
              <achieves id="21300107"><grade value="1"><condition type="talk_in" value="1" /></grade></achieves>
            </ms2>
            """;
        var dropped = new List<string>();

        List<AchievementMetadata> trophies = AchievementMapper.PlayedTrophies([first, second], Pick, new Dictionary<int, bool>(), id => $"n{id}", dropped);

        Assert.That(trophies.Select(trophy => trophy.Id), Is.EqualTo(new[] { 22200019 }));
        AchievementMetadata trophy = trophies[0];
        Assert.Multiple(() => {
            Assert.That(dropped, Is.EqualTo(new[] { "21300106 (condition type \"Talk_in\")" }));
            Assert.That((trophy.Name, trophy.AccountWide, trophy.Type, trophy.Category), Is.EqualTo(("n22200019", true, 2, AchievementCategory.Adventure)));
            Assert.That(trophy.CategoryTags, Is.EqualTo(new[] { "friendship", "social" }));
            Assert.That(trophy.Grades.Keys, Is.EquivalentTo(new[] { 1, 2 }));
            ConditionMetadata collect = trophy.Grades[1].Condition;
            Assert.That((collect.Type, collect.Value, collect.Codes?.Integers), Is.EqualTo((ConditionType.item_collect_script_function, 1L, new[] { 30000181 })));
            Assert.That(trophy.Grades[1].Reward, Is.EqualTo(new AchievementMetadataReward(AchievementRewardType.item, 20000001, 1, 1)));
            ConditionMetadata talk = trophy.Grades[2].Condition;
            Assert.That((talk.Value, talk.Codes?.Integers, talk.Target, talk.PartyCount), Is.EqualTo((5L, new[] { 11000327, 11000328 }, (ConditionMetadata.Parameters?) null, 0)));
            Assert.That(trophy.Grades[2].Reward, Is.Null);
        });

        string replaced = first.Replace("""<grade value="2"><condition type="talk_in" code="11000327, 11000328" value="5" /><reward type="nothing" value="1" /></grade>""", "");
        AchievementMetadataGrade grade = AchievementMapper.PlayedTrophies([replaced], Pick, new Dictionary<int, bool>(), _ => "", []).Single().Grades[2];
        Assert.Multiple(() => {
            Assert.That((grade.Condition.Value, grade.Condition.Codes, grade.Condition.Target, grade.Condition.PartyCount),
                Is.EqualTo((1L, (ConditionMetadata.Parameters?) null, (ConditionMetadata.Parameters?) null, 2)));
            Assert.That(grade.Reward, Is.EqualTo(new AchievementMetadataReward(AchievementRewardType.skillpoint, 0, 1, 3, 1)));
        });
    }
}
