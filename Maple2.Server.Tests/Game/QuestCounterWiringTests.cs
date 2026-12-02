using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.File.Ingest;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Party;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The quest counters of condition types that had no writer, with the quest rows' conditions (most of them CN, JP or NA
// event rows) as the ingest reads them (QuestMapper: ConvertCodes of the code and the target). Each test fails when its report is taken out.
public class QuestCounterWiringTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int QuestId = 91000001;

    private static ConditionMetadata Condition(ConditionType type, long value, string[] code, string[] target) =>
        new(type, value == 0 ? 1 : value, code.ConvertCodes(), target.ConvertCodes());

    private Quest StartQuest(params ConditionMetadata[] conditions) =>
        test.StartQuest(TestGameSession.QuestData(QuestId) with { Conditions = conditions });

    #region repeat_quest_clear (QuestManager.Complete)
    private void StartCompletion() {
        Start();
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
    }

    private Quest Completed(int id, QuestMetadataBasic basic) =>
        test.StartQuest(TestGameSession.QuestData(id) with { Basic = basic });

    // 89080063 (JP; not in the KR or NA ingest): <condition type="repeat_quest_clear" code="73000001-73000040" value="3" />: each completed
    // repeatable quest of the code counts (the guild daily quests are repeat 2); a quest completed once, or a
    // repeatable quest outside the code, does not.
    [Test]
    public void RepeatQuestClear_89080063_EachRepeatableQuestOfTheCode() {
        StartCompletion();
        Quest quest = StartQuest(Condition(ConditionType.repeat_quest_clear, 3, ["73000001-73000040"], []));
        QuestMetadataBasic basic = TestGameSession.QuestData(0).Basic;

        Assert.That(test.Session.Quest.Complete(Completed(73000001, basic)), Is.True);
        Assert.That(test.Session.Quest.Complete(Completed(73000041, basic with { Repeat = 2 })), Is.True);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        Assert.That(test.Session.Quest.Complete(Completed(73000002, basic with { Repeat = 2 })), Is.True);
        Assert.That(test.Session.Quest.Complete(Completed(73000003, basic with { Repeat = 2 })), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(2));
    }

    // 89080070 (JP): code 73000050-73000059, the guild weekly quests (repeat 3).
    [Test]
    public void RepeatQuestClear_89080070_AWeeklyQuestOfTheCode() {
        StartCompletion();
        Quest quest = StartQuest(Condition(ConditionType.repeat_quest_clear, 1, ["73000050-73000059"], []));
        QuestMetadataBasic basic = TestGameSession.QuestData(0).Basic;

        Assert.That(test.Session.Quest.Complete(Completed(73000050, basic with { Repeat = 3 })), Is.True);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }
    #endregion

    #region npc_field_elite and npc_field_boss (FieldNpc.HandleDamageDealers)
    private static NpcMetadata Ranked(int id, int npcClass, short level) {
        NpcMetadata npc = QuestConditionWiringTests.Npc(id);
        return npc with { Basic = npc.Basic with { Class = npcClass, Level = level } };
    }

    // The field of QuestConditionWiringTests' kill tests: the flat test navmesh, the npcs given, the player on it.
    private void StartField(params NpcMetadata[] npcs) {
        Start();
        typeof(FieldManager).GetField("<MapId>k__BackingField", Any)!.SetValue(Field, 2000001);
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, QuestConditionWiringTests.NpcTable(npcs));
        test.TakeSent();
    }

    private void Kill(int npcId) {
        Assert.That(Field.NpcMetadata.TryGet(npcId, out NpcMetadata? metadata), Is.True);
        FieldNpc npc = Field.SpawnNpc(metadata!, new Vector3(100, 0, 0), Vector3.Zero)!;
        var dealers = (ConcurrentDictionary<int, DamageRecordTarget>) typeof(Actor<Npc>).GetField("DamageDealers", Any)!.GetValue(npc)!;
        dealers[test.Session.Player.ObjectId] = new DamageRecordTarget(test.Session.Player);
        typeof(FieldNpc).GetMethod("HandleDamageDealers", Any)!.Invoke(npc, []);
    }

    // 89060048 (NA): <condition type="npc_field_elite" code="10" value="20" />: an elite (class 3) of level 10 or more
    // counts; a field boss, a plain monster, or an elite below level 10 does not.
    [Test]
    public void NpcFieldElite_89060048_AnEliteOfLevelTenUp() {
        StartField(Ranked(21000001, 3, 12), Ranked(21000002, 3, 9), Ranked(21000003, 4, 30), Ranked(21000004, 0, 30));
        Quest quest = StartQuest(Condition(ConditionType.npc_field_elite, 20, ["10"], []));

        Kill(21000002);
        Kill(21000003);
        Kill(21000004);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        Kill(21000001);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    // 89050128 (NA): <condition type="npc_field_boss" value="10" />, a field boss (class 4) of any level;
    // 89060049 adds code="10". An elite does not count.
    [Test]
    public void NpcFieldBoss_89050128_AFieldBoss() {
        StartField(Ranked(21000001, 4, 3), Ranked(21000002, 3, 30));
        Quest quest = StartQuest(Condition(ConditionType.npc_field_boss, 10, [], []));

        Kill(21000002);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        Kill(21000001);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }

    [Test]
    public void NpcFieldBoss_89060049_ABossOfLevelTenUp() {
        StartField(Ranked(21000001, 4, 3), Ranked(21000002, 4, 30));
        Quest quest = StartQuest(Condition(ConditionType.npc_field_boss, 20, ["10"], []));

        Kill(21000001);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
        Kill(21000002);

        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }
    #endregion

    #region music_concert_cheer_up (InstrumentHandler emote)
    private void ConcertEmote(int mapId, int skillId) {
        typeof(FieldManager).GetField("<MapId>k__BackingField", Any)!.SetValue(Field, mapId);
        new InstrumentHandler { TableMetadata = null!, BanWordStorage = null! }.Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(15);
            writer.WriteInt(skillId);
        }));
    }

    // 89000006 (CN; not in the KR or NA ingest): <condition type="music_concert_cheer_up" value="1" />, "use fireworks,
    // glowsticks or applause in Queenstown": the applaud (90210001) and the glowstick (90210002) of the concert map
    // count; the same emote on another map, or another emote, does not.
    [TestCase(Constant.PerformanceMapId, 90210001, 1)]
    [TestCase(Constant.PerformanceMapId, 90210002, 1)]
    [TestCase(Constant.PerformanceMapId, 90210003, 0)]
    [TestCase(2000001, 90210001, 0)]
    public void MusicConcertCheerUp_89000006_AnEmoteOnTheConcertMap(int mapId, int skillId, int counted) {
        Start();
        Quest quest = StartQuest(Condition(ConditionType.music_concert_cheer_up, 1, [], []));

        ConcertEmote(mapId, skillId);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(counted));
    }

    // The fireworks button of the concert dialog (mode 14) counts too; without the concert stage it is refused.
    [TestCase(true, 1)]
    [TestCase(false, 0)]
    public void MusicConcertCheerUp_89000006_TheFireworks(bool stage, int counted) {
        Start();
        if (stage) {
            typeof(FieldManager).GetField("PerformanceStage", Any)!.SetValue(Field, new PerformanceStageManager(Field));
        }
        Quest quest = StartQuest(Condition(ConditionType.music_concert_cheer_up, 1, [], []));

        new InstrumentHandler { TableMetadata = null!, BanWordStorage = null! }.Handle(test.Session, TestGameSession.Packet(writer => writer.WriteByte(14)));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(counted));
    }
    #endregion

    #region vipgm (EventRewardHandler)
    // 70300031 (feature VIPGM, off in the KR and NA ingest): <condition type="vipgm" value="1" />: the buddy event page's
    // click (EventReward 5, a 1) counts.
    [Test]
    public void Vipgm_70300031_TheCommunityButtonClick() {
        Start();
        Quest quest = StartQuest(Condition(ConditionType.vipgm, 1, [], []));

        new EventRewardHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(5);
            writer.WriteByte(1);
        }));

        Assert.That(test.Errors, Is.Empty);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
    }
    #endregion

    #region guild_trigger (TriggerContext.SetAchievement)
    // A player of the field with its own object id, in the guild.
    private TestGameSession GuildMember(int objectId, long guildId) {
        var other = new TestGameSession(test.Options);
        other.Start();
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", Any)!.SetValue(other.Session.Player, objectId);
        Field.Players[objectId] = other.Session.Player;
        other.Session.Field = Field;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(other.Session.Player, Field);
        other.Session.Player.Value.Character.GuildId = guildId;
        other.Session.Party = new PartyManager(other.World, other.Session); // no party, as a session gets at its entry
        return other;
    }

    // The player's party: the player and more members of its guild, guildMembers in all, and one of another guild.
    private void GuildParty(long guildId, int guildMembers) {
        test.Session.Player.Value.Character.GuildId = guildId;
        PartyMember Member(long characterId, long memberGuildId) => new() {
            PartyId = 5,
            Info = new PlayerInfo(new CharacterInfo(test.Session.AccountId, characterId, $"member{characterId}", "", "", Gender.Male, Job.Newbie, 20),
                "", new AchievementInfo(), []) { GuildId = memberGuildId },
        };
        PartyMember leader = Member(test.Session.CharacterId, guildId);
        var party = new Party(5, leader);
        party.Members[leader.CharacterId] = leader;
        for (int i = 1; i < guildMembers; i++) {
            party.Members[test.Session.CharacterId + i] = Member(test.Session.CharacterId + i, guildId);
        }
        party.Members[test.Session.CharacterId + 100] = Member(test.Session.CharacterId + 100, guildId + 1);
        test.Session.Party = new PartyManager(test.World, test.Session);
        typeof(PartyManager).GetField("<Party>k__BackingField", Any)!.SetValue(test.Session.Party, party);
    }

    // 89000021 (CN; not in the KR or NA ingest): <condition type="guild_trigger" code="ZakumArmDeath01" value="1"
    // target="10" />, "as a guild party (10 people)": the trigger code counts once ten members of the player's guild
    // are in its party. Members of the guild in the field but not in the party, and another guild's members, do not.
    [TestCase(9, 0)]
    [TestCase(10, 1)]
    public void GuildTrigger_89000021_TenMembersOfTheGuildInTheParty(int members, int counted) {
        Start(new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), 1, true));
        test.Session.Player.Position = Vector3.Zero;
        GuildParty(7, members);
        for (int i = 1; i <= 10; i++) {
            GuildMember(100 + i, 7); // in the field, not in the party
        }
        Quest quest = StartQuest(Condition(ConditionType.guild_trigger, 1, ["ZakumArmDeath01"], ["10"]));

        Action("""<action name="set_achievement" trigger_id="1" type="trigger" achieve="ZakumArmDeath01" />""");

        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(counted));
    }

    // A player without a guild counts no guild row.
    [Test]
    public void GuildTrigger_NoGuildCountsNothing() {
        Start(new Ms2TriggerBox(Vector3.Zero, new Vector3(300, 300, 300), 1, true));
        test.Session.Player.Position = Vector3.Zero;
        Quest quest = StartQuest(Condition(ConditionType.guild_trigger, 1, ["ZakumArmDeath01"], ["0"]));

        Action("""<action name="set_achievement" trigger_id="1" type="trigger" achieve="ZakumArmDeath01" />""");

        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(0));
    }
    #endregion
}
