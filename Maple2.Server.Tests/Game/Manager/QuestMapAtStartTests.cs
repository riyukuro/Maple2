using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Manager;

// A quest "map" condition counts a field entry (GameSession.EntryConditions). A quest started inside the map it names
// after that entry counts the entry at its start (QuestRules.CountMapAtStart); one started before the entry (the
// login's auto start quests) is counted by the entry alone, and one started in another map stays 0.
public class QuestMapAtStartTests {
    // 10003456: <condition type="map" code="52100305" value="1" />, started by the client itself at a login there.
    private const int MapQuest = 10003456;
    private const int QuestMap = 52100305;
    private const int OtherMap = 2000001;

    // 72000020: a field mission of 2000006 whose map condition names 2000074, an indoor field of 2000006, where the
    // client accepts it too (CQuestManager::vfunc_1).
    private const int Mission = 72000020;
    private const int Outdoor = 2000006;
    private const int Indoor = 2000074;
    private const int OtherIndoor = 2000070;

    private TestGameSession test = null!;
    private GameSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.Start();
        session = test.Session;
    }

    [TearDown]
    public void TearDown() => session.Dispose();

    private static QuestMetadata MapQuestData(int value = 1) => TestGameSession.QuestData(MapQuest) with {
        Conditions = [
            new ConditionMetadata(ConditionType.map, value, new ConditionMetadata.Parameters(Integers: [QuestMap]), null),
            new ConditionMetadata(ConditionType.npc, 1, new ConditionMetadata.Parameters(Integers: [11004865]), null),
        ],
    };

    private static MapMetadata LimitedMap(int id) =>
        TestGameSession.Map(id) with { Limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true) };

    private void Enter(int mapId, bool countEntry = true) {
        test.EnterMap(LimitedMap(mapId));
        session.Player.Value.Character.MapId = mapId;
        if (countEntry) {
            session.EntryConditions();
        }
    }

    private Quest Accept(QuestMetadata metadata) {
        test.Register(metadata);
        Assume.That(session.Quest.Start(metadata.Id, bypassRequirements: true), Is.EqualTo(QuestError.none));
        Assume.That(session.Quest.TryGetQuest(metadata.Id, out Quest? quest), Is.True);
        return quest!;
    }

    [Test]
    public void StartedInsideTheMap_CountsTheMap() {
        Enter(QuestMap);

        Quest quest = Accept(MapQuestData());

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
        Assert.That(quest.Conditions[1].Counter, Is.EqualTo(0));
    }

    [Test]
    public void StartedInAnotherMap_StaysZero() {
        Enter(OtherMap);

        Quest quest = Accept(MapQuestData());

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
    }

    // Value 2 so a second count of the same entry would show.
    [Test]
    public void StartedBeforeTheEntry_TheEntryCountsOnce() {
        Enter(QuestMap, countEntry: false);

        Quest quest = Accept(MapQuestData(2));
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        session.EntryConditions();

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    // A new field of the same map whose entry is not counted yet: the counted entry was the old field's.
    [Test]
    public void StartedInANewFieldBeforeItsEntry_TheEntryCountsOnce() {
        Enter(QuestMap);
        Enter(QuestMap, countEntry: false);

        Quest quest = Accept(MapQuestData(2));
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        session.EntryConditions();

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    // The start counts the entry once; the next entry of the map counts again, as any entry does.
    [Test]
    public void StartedInsideTheMap_TheNextEntryCountsAgain() {
        Enter(QuestMap);

        Quest quest = Accept(MapQuestData(2));
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
        Enter(QuestMap);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(2));
    }

    // The counted start goes out in the Start packet (the client sets each sent count, CQuest::DecodeStart).
    [Test]
    public void StartedInsideTheMap_TheStartPacketCarriesTheCount() {
        Enter(QuestMap);
        test.TakeSent();

        Quest quest = Accept(MapQuestData());

        string[] sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Quest).Select(Convert.ToHexString).ToArray();
        Assert.That(sent, Does.Contain(Convert.ToHexString(QuestPacket.Start(quest).ToArray())));
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    private QuestMetadata MissionData(int code) {
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(),
            new Dictionary<int, int> { [Indoor] = Outdoor, [OtherIndoor] = 2000001 }));
        // The tables a completion reads.
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        QuestMetadata metadata = TestGameSession.QuestData(Mission, QuestType.FieldMission) with {
            Conditions = [new ConditionMetadata(ConditionType.map, 1, new ConditionMetadata.Parameters(Integers: [code]), null)],
        };
        return metadata with { Basic = metadata.Basic with { ProgressMaps = [Outdoor] } };
    }

    // Accepted inside its indoor field, the field mission counts that field's entry and is completed at once, as the
    // update filling it would complete it.
    [Test]
    public void FieldMissionStartedInsideTheMap_CountsAndCompletes() {
        Enter(Indoor);

        Quest quest = Accept(MissionData(Indoor));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
        Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
    }

    // A field the client does not track the mission in (not its map, not an indoor field of it) counts nothing at the
    // start, as its entry counts nothing (FieldMissionTracked).
    [Test]
    public void FieldMissionStartedInAnUntrackedField_StaysZero() {
        Enter(OtherIndoor);

        Quest quest = Accept(MissionData(OtherIndoor));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        Assert.That(quest.State, Is.EqualTo(QuestState.Started));
    }

    // 70200048 (to 70200053): <condition type="map" code="2000001" value="1" guildPartyCount="3" />. The party rule is
    // read at the start (ConditionUtil.Check), as at an entry: a party with 3 members of the player's guild counts the
    // map it was started in, one with 2 does not.
    private const int GuildQuest = 70200048;
    private const int GuildMap = 2000001;

    private void GuildParty(int members) {
        const long guildId = 7;
        session.Player.Value.Character.GuildId = guildId;
        PartyMember Member(long accountId, long characterId) => new() {
            PartyId = 5,
            Info = new PlayerInfo(new CharacterInfo(accountId, characterId, $"member{characterId}", "", "", Gender.Male, Job.Newbie, 50),
                "", new AchievementInfo(), []) { GuildId = guildId },
        };
        PartyMember leader = Member(session.AccountId, session.CharacterId);
        var party = new Party(5, leader);
        party.Members[leader.CharacterId] = leader;
        for (int i = 1; i < members; i++) {
            party.Members[session.CharacterId + i] = Member(session.AccountId + i, session.CharacterId + i);
        }
        session.Party = new PartyManager(test.World, session);
        typeof(PartyManager).GetField("<Party>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Party, party);
    }

    [TestCase(3, 1)]
    [TestCase(2, 0)]
    public void GuildPartyQuestStartedInsideTheMap_CountsWithTheParty(int members, int counter) {
        PartyManager noParty = session.Party;
        GuildParty(members);
        try {
            Enter(GuildMap);
            Assume.That(session.Party.GuildMemberCount(), Is.EqualTo(members));

            Quest quest = Accept(TestGameSession.QuestData(GuildQuest) with {
                Conditions = [new ConditionMetadata(ConditionType.map, 1, new ConditionMetadata.Parameters(Integers: [GuildMap]), null,
                    GuildPartyCount: 3)],
            });

            Assert.That(test.Errors, Is.Empty);
            Assert.That(quest.Conditions[0].Counter, Is.EqualTo(counter));
        } finally {
            session.Party = noParty;
        }
    }
}
