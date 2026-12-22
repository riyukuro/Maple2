using System.Collections.Generic;
using System;
using System.Linq;
using System.Xml;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Metadata;

// MS2_PLAYED_CLIENT_XML: quests the played client's quest table lacks are marked, and the server neither starts,
// offers nor sends them.
public class PlayedClientQuestsTests {
    // The filter the ingest passes: here feature Off is not enabled.
    private static bool Available(XmlElement node) => node.GetAttribute("feature") != "Off";

    [Test]
    public void Ids_AreTheQuestsWithAnEnabledFeature() {
        var table = new XmlDocument();
        table.LoadXml("""
            <ms2>
              <quest id="100"><basic /></quest>
              <quest id="101" feature="Off"><basic /></quest>
              <quest id="102" feature="On" />
              <quest id="0" />
              <quest id="x" />
              <other id="103" />
            </ms2>
            """);

        Assert.That(PlayedClientQuests.Ids(table, Available).OrderBy(id => id), Is.EqualTo(new[] { 100, 102 }));
    }

    // The client keeps a quest without testing a locale (unlike item environments).
    [Test]
    public void Ids_IgnoreTheLocale() {
        var table = new XmlDocument();
        table.LoadXml("""<ms2><quest id="100" locale="KR" /></ms2>""");

        Assert.That(PlayedClientQuests.Ids(table, node => node.GetAttribute("feature") == ""), Is.EqualTo(new[] { 100 }));
    }

    // guildLevel only with the attribute (0 is a require), vip and the equipment list; every enabled quest has a row.
    [Test]
    public void Requires_AreTheGuildLevelVipAndEquipment() {
        var table = new XmlDocument();
        table.LoadXml("""
            <ms2>
              <quest id="90000720"><require level="17" guildLevel="0" /></quest>
              <quest id="70700061"><require maxLevel="99" vip="1" /></quest>
              <quest id="95000001"><require level="10" equipment="11850151, 11850152" /></quest>
              <quest id="95000002" feature="Off"><require equipment="1" /></quest>
              <quest id="100"><require level="1" /></quest>
            </ms2>
            """);

        var requires = PlayedClientQuests.Requires(table, Available);

        Assert.Multiple(() => {
            Assert.That(requires.Keys.OrderBy(id => id), Is.EqualTo(new[] { 100, 70700061, 90000720, 95000001 }));
            Assert.That((requires[90000720].GuildLevel, requires[90000720].Vip), Is.EqualTo((0, false)));
            Assert.That((requires[70700061].GuildLevel, requires[70700061].Vip), Is.EqualTo((-1, true)));
            Assert.That(requires[95000001].Equipment, Is.EqualTo(new[] { 11850151, 11850152 }));
        });
    }

    // The table's require values, not the pack's: the home quest the client offers from level 5 is level 12 in the
    // pack, and the pack lists every base job where the table names none.
    [Test]
    public void Requires_AreTheValuesOfTheTable() {
        var table = new XmlDocument();
        table.LoadXml("""
            <ms2>
              <quest id="90000660"><require level="5" /></quest>
              <quest id="90000661"><require level="5" maxLevel="40" quest="90000660" selectableQuest="7,8" job="10, 90" achievement="3" achievementGrade="2" gearScore="100" unrequire="9" unrequireGroup="4" progressQuest="6" /></quest>
              <quest id="90000662" />
            </ms2>
            """);

        var requires = PlayedClientQuests.Requires(table, Available);

        Assert.Multiple(() => {
            Assert.That(requires[90000660].Level, Is.EqualTo((short) 5));
            Assert.That(requires[90000660].Job, Is.Empty);
            PlayedClientQuests.PlayedRequire second = requires[90000661];
            Assert.That((second.Level, second.MaxLevel, second.Quest, second.SelectableQuest, second.Job),
                Is.EqualTo(((short) 5, (short) 40, new[] { 90000660 }, new[] { 7, 8 }, new[] { 10, 90 })));
            Assert.That((second.Achievement, second.AchievementGrade, second.GearScore), Is.EqualTo((3, 2, 100)));
            Assert.That((second.Unrequire, second.UnrequireGroup, second.ProgressQuest), Is.EqualTo((new[] { 9 }, new[] { 4 }, new[] { 6 })));
            PlayedClientQuests.PlayedRequire third = requires[90000662];
            Assert.That((third.GuildLevel, third.Vip, third.Level, third.MaxLevel, third.Job, third.Quest), Is.EqualTo((-1, false, (short) 0, (short) 0, Array.Empty<int>(), Array.Empty<int>())));
        });
    }

    private static QuestMetadataRequire PackRequire() =>
        new(Level: 12, MaxLevel: 0, Job: [JobCode.Knight, JobCode.Berserker], Quest: [90000660], SelectableQuest: [], Achievement: 0,
            UnrequiredAchievement: (0, 0), GearScore: 0, FameGrade: 2, Weekdays: [1], Mentor: true);

    // The table's values replace the pack's; what the table does not hold (here fameGrade, weekdays, mentor) stays.
    [Test]
    public void Apply_PutsTheTableOverThePack() {
        var table = new XmlDocument();
        table.LoadXml("""<ms2><quest id="90000661"><require level="5" guildLevel="3" vip="1" equipment="11850151" /></quest></ms2>""");

        QuestMetadataRequire require = PlayedClientQuests.Apply(PackRequire(), PlayedClientQuests.Requires(table, Available)[90000661]);

        Assert.Multiple(() => {
            Assert.That(require.Level, Is.EqualTo((short) 5));
            Assert.That(require.Job, Is.Empty);
            Assert.That(require.Quest, Is.Empty);
            Assert.That((require.GuildLevel, require.Vip, require.Equipment), Is.EqualTo((3, true, new[] { 11850151 })));
            Assert.That((require.FameGrade, require.Weekdays, require.Mentor), Is.EqualTo((2, new[] { 1 }, true)));
        });
    }

    // The start and complete npcs of the enabled quests, 0 for a missing element or attribute (the played client moved
    // the completion of 10003408 from 11004779 to 11000074, which the server's quest files still name).
    [Test]
    public void Npcs_AreTheStartAndCompleteNpcOfTheEnabledQuests() {
        var table = new XmlDocument();
        table.LoadXml("""
            <ms2>
              <quest id="10003408"><start npc="11004778" /><complete npc="11000074" /></quest>
              <quest id="101" feature="Off"><start npc="1" /><complete npc="2" /></quest>
              <quest id="102"><complete npc="5" /></quest>
              <quest id="103"><start /></quest>
            </ms2>
            """);

        var npcs = PlayedClientQuests.Npcs(table, Available);

        Assert.That(npcs.Keys.OrderBy(id => id), Is.EqualTo(new[] { 102, 103, 10003408 }));
        Assert.That(npcs[10003408], Is.EqualTo((11004778, 11000074)));
        Assert.That(npcs[102], Is.EqualTo((0, 5)));
        Assert.That(npcs[103], Is.EqualTo((0, 0)));
    }

    private static QuestMetadataBasic Basic(bool notInPlayedClient) =>
        new(ChapterId: 0, Type: QuestType.EpicQuest, Account: 0, StandardLevel: 1, Forfeitable: true, EventTag: string.Empty,
            AutoStart: false, Disabled: false, UsePostbox: false, StartNpc: 0, CompleteNpc: 0, CompleteMaps: null, ProgressMaps: null,
            NotInPlayedClient: notInPlayedClient);

    // A stored quest with one condition; the parts of the metadata the update does not read are left out.
    private static Quest Stored(int id, bool notInPlayedClient, QuestState state, ConditionType type) {
        var condition = new ConditionMetadata(type, 3, null, null);
        var metadata = new QuestMetadata(id, null, Basic(notInPlayedClient), null!, null!, null!, null!, null!, null!, null!,
            null, null, null, QuestEventMissionType.none, [condition]);
        var quest = new Quest(metadata) { State = state };
        quest.Conditions.Add(0, new Quest.Condition(condition));
        return quest;
    }

    // A stored quest the played client lacks gets no condition update (the client never loaded it); the others
    // still do when started and with a condition of the type.
    [Test]
    public void UpdateCandidates_LeaveOutQuestsThePlayedClientLacks() {
        Quest[] quests = [
            Stored(1, false, QuestState.Started, ConditionType.npc),
            Stored(2, true, QuestState.Started, ConditionType.npc),
            Stored(3, false, QuestState.Completed, ConditionType.npc),
            Stored(4, false, QuestState.Started, ConditionType.item_collect),
        ];

        Assert.That(QuestRules.UpdateCandidates(quests, ConditionType.npc).Select(quest => quest.Id), Is.EqualTo(new[] { 1 }));
    }

    // Without the mark (no played client given, or data ingested before the mark) every quest is known.
    [Test]
    public void Known_NotAQuestThePlayedClientLacks() {
        var basic = new QuestMetadataBasic(ChapterId: 0, Type: QuestType.EpicQuest, Account: 0, StandardLevel: 1, Forfeitable: true,
            EventTag: string.Empty, AutoStart: true, Disabled: false, UsePostbox: false, StartNpc: 0, CompleteNpc: 0,
            CompleteMaps: null, ProgressMaps: null);

        Assert.Multiple(() => {
            Assert.That(PlayedClientQuests.Known(basic), Is.True);
            Assert.That(PlayedClientQuests.Known(basic with { NotInPlayedClient = true }), Is.False);
        });
    }

    // The ingest adds the quests of the played client's table the data pack lacks, from the played client's own quest
    // files (KR Live 70000025, the level 70 guide quest the client lists at every field entry); a pack quest stays the
    // pack's, and an id outside the table is not added.
    [Test]
    public void Ingest_AddsThePlayedQuestsThePackLacks() {
        var pack = new[] { (10003408, "pack"), (100, "pack") };
        var played = new[] { (10003408, "played"), (70000025, "played"), (5, "played") };
        int playedOnly = 0;

        var quests = Maple2.File.Ingest.Mapper.QuestMapper.PackThenPlayed(pack, () => played, quest => quest.Item1,
            new System.Collections.Generic.HashSet<int> { 10003408, 100, 70000025 }, () => playedOnly++).ToList();

        Assert.Multiple(() => {
            Assert.That(quests, Is.EqualTo(new[] { (10003408, "pack"), (100, "pack"), (70000025, "played") }));
            Assert.That(playedOnly, Is.EqualTo(1));
            Assert.That(Maple2.File.Ingest.Mapper.QuestMapper.PackThenPlayed(pack, () => played, quest => quest.Item1, null),
                Is.EqualTo(pack));
        });
    }

    // A quest both the pack and the played client's table have takes the table's row (the client reads only the table,
    // questdata.cpp:1800): the pack gave 40002772 the placeholder exp 2067175 where the table has 9485626. A pack quest
    // the table lacks stays the pack's, a table quest the pack lacks is added after the pack, an id is mapped once, and
    // without a table the pack is mapped as it is.
    [Test]
    public void Ingest_TakesTheTableRowOverThePacksForAQuestBothHave() {
        var pack = new[] { (40002772, "pack"), (100, "pack"), (40002772, "pack again") };
        var played = new[] { (40002772, "table"), (70000025, "table"), (5, "table") };
        var merged = new System.Collections.Generic.List<(string, string)>();
        int playedOnly = 0;

        var quests = Maple2.File.Ingest.Mapper.QuestMapper.PlayedOverPack(pack, () => played, quest => quest.Item1,
            new System.Collections.Generic.HashSet<int> { 40002772, 70000025 }, (packRow, tableRow) => {
                merged.Add((packRow.Item2, tableRow.Item2));
                return tableRow;
            }, () => playedOnly++).ToList();

        Assert.Multiple(() => {
            Assert.That(quests, Is.EqualTo(new[] { (40002772, "table"), (100, "pack"), (70000025, "table") }));
            Assert.That(merged, Is.EqualTo(new[] { ("pack", "table") }));
            Assert.That(playedOnly, Is.EqualTo(1));
            Assert.That(Maple2.File.Ingest.Mapper.QuestMapper.PlayedOverPack(pack, () => played, quest => quest.Item1, null,
                (_, tableRow) => tableRow), Is.EqualTo(pack));
        });
    }

    // The ingest log counts, per field, the quests whose table value differs from the pack's.
    [Test]
    public void Differences_NameTheFieldsWhoseTableValueDiffers() {
        var pack = new Maple2.File.Parser.Xml.Quest.QuestData();
        pack.completeReward.exp = 2067175;
        pack.basic.account = 2;
        var table = new Maple2.File.Parser.Xml.Quest.QuestData();
        table.completeReward.exp = 9485626;
        table.basic.account = 2;

        Assert.Multiple(() => {
            Assert.That(Maple2.File.Ingest.Mapper.QuestMapper.Differences(pack, table), Is.EqualTo(new[] { "exp" }));
            Assert.That(Maple2.File.Ingest.Mapper.QuestMapper.Differences(table, table), Is.Empty);
        });
    }

    // The played client's quests are the rows of its quest table whose feature is on, then its quest files for the ids
    // the table lacks: a newer client keeps some quests only in the table (the restored KR client: 10003449, the main
    // quest after 10003448, has no quest file), and the ingest used to drop them. The client reads only the table, so a
    // table row wins over a quest file (restored KR: 28 quest files say account 2 where the table says 1, 80000644
    // among them); an id is read once.
    [Test]
    public void Ingest_ReadsThePlayedQuestTableRowsBeforeTheQuestFiles() {
        static Maple2.File.Parser.Xml.Quest.QuestDataNew Row(int id, string feature, int account = 0) {
            var row = new Maple2.File.Parser.Xml.Quest.QuestDataNew { id = id, _feature = feature };
            row.basic.account = account;
            return row;
        }
        var fileQuest = new Maple2.File.Parser.Xml.Quest.QuestData();
        fileQuest.basic.account = 2;
        var files = new (int, string, Maple2.File.Parser.Xml.Quest.QuestData)[] {
            (80000644, "file", fileQuest),
            (70000026, "file", new Maple2.File.Parser.Xml.Quest.QuestData()),
        };
        var table = new (int, string, Maple2.File.Parser.Xml.Quest.QuestDataNew)[] {
            (80000644, "table", Row(80000644, "", account: 1)),
            (10003449, "table", Row(10003449, "EpicApocalypse03")),
            (10003449, "second", Row(10003449, "")),
            (10003462, "table", Row(10003462, "Off")),
        };
        var known = new System.Collections.Generic.HashSet<int> { 10003408, 80000644, 10003449 };
        var pack = new (int, string, Maple2.File.Parser.Xml.Quest.QuestData)[] { (10003408, "pack", new Maple2.File.Parser.Xml.Quest.QuestData()) };

        var played = Maple2.File.Ingest.Mapper.QuestMapper.PlayedQuests(files, table, feature => feature != "Off").ToList();
        var quests = Maple2.File.Ingest.Mapper.QuestMapper.PackThenPlayed(pack, () => played, quest => quest.Item1, known)
            .Select(quest => (quest.Item1, quest.Item2)).ToList();

        Assert.Multiple(() => {
            Assert.That(played.Select(quest => (quest.Id, quest.Name)),
                Is.EqualTo(new[] { (80000644, "table"), (10003449, "table"), (70000026, "file") }));
            Assert.That(played[0].Data.basic.account, Is.EqualTo(1), "the table's row, not the file's");
            Assert.That(quests, Is.EqualTo(new[] { (10003408, "pack"), (80000644, "table"), (10003449, "table") }),
                "70000026 is not in the table: not a quest of the played client");
            Assert.That(Maple2.File.Ingest.Mapper.QuestMapper.PlayedQuests(files, null, _ => true).Select(quest => quest.Id),
                Is.EqualTo(new[] { 80000644, 70000026 }), "no quest table: the quest files only");
        });
    }

    // A quest table row keeps its id on <quest> and its reward items as <v> children (QuestDataTable::LoadQuestData,
    // questdata.cpp:1425-1440), which the quest file shape the parser reads does not see: the table-only quests came
    // in with no reward item. Complete items are the job rows (the client shows each to the jobs it suits), accept items
    // are given as they are, and an item whose feature is off is left out (QuestRewardItem::LoadXml).
    [Test]
    public void ReadQuestTable_TakesTheRowIdAndTheRewardItems() {
        const string xml = """
            <ms2>
              <quest id="70000025" feature="ExtendLevel80"><basic questType="3" autoStart="1" /><require maxLevel="99" /><completeReward exp="5"><v code="20302349" rank="1" count="1" /><v code="20302350" rank="2" count="3" feature="Off" /></completeReward><acceptReward><v code="20000001" rank="1" count="2" /></acceptReward><start npc="11000001" /><complete npc="11000002" /><condition type="level" target="70" value="1" /></quest>
              <quest id="10003449" feature="EpicApocalypse03"><basic questType="0" /></quest>
            </ms2>
            """;

        var rows = Maple2.File.Ingest.Mapper.QuestMapper.ReadQuestTable(xml, feature => feature != "Off");

        Assert.Multiple(() => {
            Assert.That(rows.Select(row => (row.id, row.basic.questID, row.Feature)),
                Is.EqualTo(new[] { (70000025, 70000025, "ExtendLevel80"), (10003449, 10003449, "EpicApocalypse03") }));
            Assert.That(rows[0].basic.autoStart, Is.True);
            Assert.That(rows[0].require.maxLevel, Is.EqualTo(99));
            Assert.That(rows[0].completeReward.exp, Is.EqualTo(5));
            Assert.That(rows[0].completeReward.essentialJobItem.Select(item => (item.code, item.rank, item.count)),
                Is.EqualTo(new[] { (20302349, 1, 1) }));
            Assert.That(rows[0].completeReward.essentialItem, Is.Empty);
            Assert.That(rows[0].acceptReward.essentialItem.Select(item => (item.code, item.rank, item.count)),
                Is.EqualTo(new[] { (20000001, 1, 2) }));
            Assert.That((rows[0].start.npc, rows[0].complete.npc), Is.EqualTo((11000001, 11000002)));
            Assert.That(rows[1].completeReward.essentialJobItem, Is.Empty);
        });
    }

    // A quest's update can complete it and start the next one, so the candidates do not follow the held quests.
    [Test]
    public void UpdateCandidates_AQuestStartedByAnUpdate_DoesNotEndTheLoop() {
        var quests = new List<Quest> {
            Stored(1, false, QuestState.Started, ConditionType.npc),
            Stored(2, false, QuestState.Started, ConditionType.npc),
        };
        var updated = new List<int>();

        Assert.DoesNotThrow(() => {
            foreach (Quest quest in QuestRules.UpdateCandidates(quests, ConditionType.npc)) {
                updated.Add(quest.Id);
                quests.Add(Stored(10 + quest.Id, false, QuestState.Started, ConditionType.npc));
            }
        });

        Assert.That(updated, Is.EqualTo(new[] { 1, 2 }));
    }
}
