using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Config;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Quest 2 (accept) and Quest 4 (complete): each refusal is answered with the client's own text (Quest 0) and gives
// nothing, a repeated request gives its reward once, and a completion is sent in the order KMS2 sends it. Made-up
// quest and item ids.
public class QuestHandlerTests {
    private const int QuestId = 90000001;
    private const int RewardId = 20000001;
    private const int Npc = 11000001;

    private TestGameSession test = null!;
    private QuestHandler handler = null!;

    // A quest of the popup talk: accepted and completed without an npc on the field.
    // A weekly quest (repeat 3) starts over on Friday, as nearly all of the game's do: without a day (0) the client's rule
    // starts it over at once on a Saturday.
    private static QuestMetadata Data(bool acceptItem = false, bool remote = true, int remoteMap = 0, int repeat = 0,
        QuestType type = QuestType.EpicQuest, bool dungeonClear = false) {
        QuestMetadata data = TestGameSession.QuestData(QuestId, type);
        return data with {
            Basic = data.Basic with { CompleteNpc = Npc, Forfeitable = true, Repeat = repeat, ResetWeekday = repeat == 3 ? 6 : 0 },
            RemoteAccept = new QuestRemoteAccept(QuestRemoteType.Popup, 0),
            RemoteComplete = new QuestRemoteComplete(remote ? QuestRemoteType.Popup : QuestRemoteType.None, remoteMap, dungeonClear),
            AcceptReward = data.AcceptReward with { EssentialItem = acceptItem ? [new QuestMetadataReward.Item(RewardId, 1, 1)] : [] },
            CompleteReward = data.CompleteReward with { Meso = 100, Exp = 10, EssentialItem = [new QuestMetadataReward.Item(RewardId, 1, 2)] },
            Conditions = [new ConditionMetadata(ConditionType.jump, 1, null, null)],
        };
    }

    private GameSession Login(bool fullBag = false, TestGameSession? prepared = null) {
        test = prepared ?? new TestGameSession();
        test.Register(TestGameSession.Metadata(RewardId));
        if (fullBag) {
            test.Store(TestGameSession.Metadata(20000009));
            test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabMiscCount = [1, 0] });
        }
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new QuestMaskNpcTable(new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>()));
        GameSession session = test.Start();
        handler = new QuestHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata };
        test.TakeSent();
        return session;
    }

    // A login whose config is loaded from the database, for a claim that stores it (the exploration round).
    private GameSession ConfigLogin() {
        GameSession session = Login();
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Newbie] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [], [SkillRank.Awakening] = [],
            }, []),
        }));
        test.SetTable(new PrestigeLevelRewardTable(new Dictionary<int, PrestigeLevelRewardMetadata>()));
        using (GameStorage.Request db = test.Storage.Context()) {
            session.Config = new ConfigManager(db, session);
        }
        test.TakeSent();
        return session;
    }

    private static int ExplorationPoints(ConfigManager config) {
        var attributes = (StatAttributes) typeof(ConfigManager).GetField("statAttributes", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(config)!;
        return attributes.Sources[AttributePointSource.Exploration];
    }

    // The exploration skill points of each job rank (0 base, 1 awakening).
    private static int[] ExplorationSkillPoints(ConfigManager config) {
        var points = (SkillPoint) typeof(ConfigManager).GetField("skillPoints", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(config)!;
        return [points[SkillPointSource.Exploration][0], points[SkillPointSource.Exploration][1]];
    }

    // The exploration progress stored in the character's config row.
    private int StoredExploration(GameSession session) {
        using GameStorage.Request db = test.Storage.Context();
        return new ConfigManager(db, session).ExplorationProgress;
    }

    // A started quest with its one condition met or open.
    private Quest Started(bool met = true, bool remote = true, int remoteMap = 0, QuestType type = QuestType.EpicQuest,
        bool dungeonClear = false) {
        Quest quest = test.StartQuest(Data(remote: remote, remoteMap: remoteMap, type: type, dungeonClear: dungeonClear));
        quest.Conditions[0].Counter = met ? 1 : 0;
        return quest;
    }

    private void Accept(GameSession session, int questId = QuestId, int npcObjectId = 0) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(2);
            writer.WriteInt(questId);
            writer.WriteInt(npcObjectId);
        }));
    }

    private void Complete(GameSession session, int questId = QuestId, int npcObjectId = 0) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteInt(questId);
            writer.WriteInt(npcObjectId);
            writer.WriteInt(0);
        }));
    }

    // A page's claim button (Quest 0x18, 0x1b, 0x1d, 0x27): the mode and the quest id.
    private void Claim(GameSession session, byte mode) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(mode);
            writer.WriteInt(QuestId);
        }));
    }

    private void Abandon(GameSession session) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(6);
            writer.WriteInt(QuestId);
        }));
    }

    // A quest of an npc is not completed without the npc (the popup talk's request) or with an npc that is not on
    // the field; twice the same.
    [TestCase(0)]
    [TestCase(77)]
    public void Complete_AwayFromTheQuestsNpcGivesNothing(int npcObjectId) {
        GameSession session = Login();
        Quest quest = Started(remote: false);
        long meso = session.Currency.Meso;

        Complete(session, npcObjectId: npcObjectId);
        Complete(session, npcObjectId: npcObjectId);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Error(QuestError.s_quest_error_consume_fail), Error(QuestError.s_quest_error_consume_fail),
            }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(0));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Each claim mode completes only a quest its pages list: 0x18 daily missions (the daily mission page, the level-up
    // guide), 0x1b the quests of a running level-up package or time run, 0x1d those of the running mentoring season,
    // 0x27 wedding missions. Any other quest due stays in progress with the refusal text (it is completed at its npc).
    // The event: 0 none, 1 a level-up package, 2 a time run, 3 a ReturnUser season, each listing the quest.
    [TestCase((byte) 0x18, QuestType.DailyMission, 0, true)]
    [TestCase((byte) 0x18, QuestType.EpicQuest, 0, false)]
    [TestCase((byte) 0x18, QuestType.WorldQuest, 0, false)]
    [TestCase((byte) 0x18, QuestType.EventQuest, 0, false)]
    [TestCase((byte) 0x18, QuestType.GuildQuest, 0, false)]
    [TestCase((byte) 0x18, QuestType.EventMission, 1, false)]
    [TestCase((byte) 0x1b, QuestType.EventMission, 1, true)]
    [TestCase((byte) 0x1b, QuestType.EventMission, 2, true)]
    [TestCase((byte) 0x1b, QuestType.EventMission, 0, false)]
    [TestCase((byte) 0x1b, QuestType.EventMission, 3, false)]
    [TestCase((byte) 0x1b, QuestType.EpicQuest, 0, false)]
    [TestCase((byte) 0x1d, QuestType.MentoringMission, 3, true)]
    [TestCase((byte) 0x1d, QuestType.MentoringMission, 0, false)]
    [TestCase((byte) 0x1d, QuestType.MentoringMission, 1, false)]
    [TestCase((byte) 0x27, QuestType.WeddingMission, 0, true)]
    [TestCase((byte) 0x27, QuestType.EventMission, 1, false)]
    [TestCase((byte) 0x27, QuestType.DailyMission, 0, false)]
    public void Claim_CompletesOnlyTheQuestsItsPagesList(byte mode, QuestType type, int listingEvent, bool completed) {
        var prepared = new TestGameSession();
        switch (listingEvent) {
            case 1:
                prepared.AddEvent(1, GameEventType.LevelUpPackage, new LevelUpPackage(RewardId, $"90000009,{QuestId}"));
                break;
            case 2:
                prepared.AddEvent(1, GameEventType.TimeRunEvent, new TimeRunEvent(0, [new TimeRunEvent.Quest(QuestId, 3, 1)],
                    new Dictionary<int, RewardItem>(), default));
                break;
            case 3:
                prepared.AddEvent(1, GameEventType.ReturnUser, new ReturnUser(1, [QuestId], 0, default, 0, 0));
                break;
        }
        GameSession session = Login(prepared: prepared);
        Quest quest = Started(remote: false, type: type);
        long meso = session.Currency.Meso;

        Claim(session, mode);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(completed ? QuestState.Completed : QuestState.Started));
            Assert.That(session.Currency.Meso, Is.EqualTo(completed ? meso + 100 : meso));
            Assert.That(Held(session), Is.EqualTo(completed ? 2 : 0));
            if (!completed) {
                Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            }
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // An npc of the session's field with this object id (only its id is set).
    private static void AddNpc(GameSession session, int objectId, int npcId, int kind = 0) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var metadata = (NpcMetadata) RuntimeHelpers.GetUninitializedObject(typeof(NpcMetadata));
        typeof(NpcMetadata).GetField("<Id>k__BackingField", any)!.SetValue(metadata, npcId);
        var basic = (NpcMetadataBasic) RuntimeHelpers.GetUninitializedObject(typeof(NpcMetadataBasic));
        typeof(NpcMetadataBasic).GetField("<Kind>k__BackingField", any)!.SetValue(basic, kind);
        typeof(NpcMetadata).GetField("<Basic>k__BackingField", any)!.SetValue(metadata, basic);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));
        // At the player's place (a quest request's npc must be within talk reach).
        typeof(Actor<Npc>).GetField("<Transform>k__BackingField", any)!.SetValue(npc, new Maple2.Tools.VectorMath.Transform { Position = session.Player.Position });
        session.Field!.Npcs[objectId] = npc;
    }

    // The talk names its npc by object id: the quest's complete npc on the field completes the quest.
    [Test]
    public void Complete_AtTheQuestsNpcOnTheField() {
        GameSession session = Login();
        Quest quest = Started(remote: false);
        AddNpc(session, 55, Npc);

        Complete(session, npcObjectId: 55);

        Assert.Multiple(() => {
            Assert.That(Convert.ToHexString(test.TakeSent()[0]), Is.EqualTo(Convert.ToHexString(QuestPacket.Complete(quest).ToArray())));
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(Held(session), Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Another npc of the field is not the quest's.
    [Test]
    public void Complete_AtAnotherNpcOfTheFieldGivesNothing() {
        GameSession session = Login();
        Quest quest = Started(remote: false);
        AddNpc(session, 55, Npc + 1);

        Complete(session, npcObjectId: 55);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(Held(session), Is.EqualTo(0));
        });
    }

    // The quest's npc out of its talk reach (the client ends a talk out of reach, uitalkcinematic.cpp:1624): the
    // completion is refused as at another npc. Before, the npc counted from anywhere on the field.
    [Test]
    public void Complete_AtTheQuestsNpcOutOfReachGivesNothing() {
        GameSession session = Login();
        Quest quest = Started(remote: false);
        AddNpc(session, 55, Npc);
        session.Field!.Npcs[55].Position = new System.Numerics.Vector3(5000, 0, 0);

        Complete(session, npcObjectId: 55);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
        });
    }

    // The alliance window's completion (NpcTalk 8 mode 2) is open only in a talk with an officer of the quest's
    // alliance, as its accept (mode 0) checks: without one it is refused.
    [Test]
    public void AllianceWindowComplete_OutsideAnOfficersTalkGivesNothing() {
        GameSession session = Login();
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType> { [101] = AllianceType.MapleAlliance }));
        Quest quest = Started(remote: false, type: QuestType.AllianceQuest);

        NpcTalkHandler.HandleAllianceQuest(session, quest.Id, 2);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
        });
    }

    // A remote completion that names a field is taken on that field only (the client offers it only there).
    [TestCase(0, true)]
    [TestCase(1, false)]
    public void Complete_RemoteOnItsField(int mapOffset, bool expected) {
        GameSession session = Login();
        Quest quest = Started(remoteMap: session.Player.Value.Character.MapId + mapOffset);

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(expected ? QuestState.Completed : QuestState.Started));
            Assert.That(Held(session), Is.EqualTo(expected ? 2 : 0));
            if (!expected) {
                Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            }
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A remote completion with requireDungeonClear (10003060/61/65) is taken only after a dungeon or mini game result
    // was shown on the field since its entry (CStoryQuest::FUN_14180fc80, stringtable.cpp:342-345): before it the
    // client's own text and nothing given (old code completed it), after it the reward; a field entry clears the mark.
    [TestCase(false, false, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, false)]
    public void Complete_RemoteRequireDungeonClear(bool resultShown, bool enteredSince, bool expected) {
        GameSession session = Login();
        Quest quest = Started(remoteMap: session.Player.Value.Character.MapId, dungeonClear: true);
        if (resultShown) {
            session.Quest.MarkDungeonResult();
        }
        if (enteredSince) {
            session.Quest.ClearDungeonResultMark();
        }

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(expected ? QuestState.Completed : QuestState.Started));
            Assert.That(Held(session), Is.EqualTo(expected ? 2 : 0));
            if (!expected) {
                Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            }
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Abandon (Quest 6 with the quest id, answered with the same): the quest is dropped; a second request and a
    // request for a completed quest have no answer and change nothing.
    [Test]
    public void Abandon_DropsAStartedQuestOnce() {
        GameSession session = Login();
        test.Register(Data());
        Accept(session);
        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.True);
        test.TakeSent();

        Abandon(session);
        Abandon(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { "5200" + "06" + "814A5D05" }));
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.False);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [Test]
    public void Abandon_OfACompletedQuestKeepsIt() {
        GameSession session = Login();
        Quest quest = Started();
        quest.State = QuestState.Completed;
        quest.CompletionCount = 1;

        Abandon(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.True);
        });
    }

    // A daily quest completed on an earlier day, accepted again and abandoned goes back to the row it was: completed
    // with its count and the times of that completion, so the accept the client offers again is taken again.
    [Test]
    public void Abandon_OfAQuestStartedAgainPutsItsCompletionBack() {
        GameSession session = Login();
        QuestMetadata daily = Data(repeat: 2);
        test.Register(daily);
        Quest quest = test.StartQuest(daily);
        quest.State = QuestState.Completed;
        quest.CompletionCount = 3;
        quest.StartTime = 1700000000;
        quest.EndTime = 1700000600;

        Accept(session);
        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(quest.StartTime, Is.GreaterThan(1700000600));
            Assert.That(quest.EndTime, Is.EqualTo(0));
        });
        test.TakeSent();

        Abandon(session);
        Abandon(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { "5200" + "06" + "814A5D05" }));
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? held), Is.True);
            Assert.That(held, Is.SameAs(quest));
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(quest.CompletionCount, Is.EqualTo(3));
            Assert.That(quest.StartTime, Is.EqualTo(1700000000));
            Assert.That(quest.EndTime, Is.EqualTo(1700000600));
        });

        // The client dropped the quest and offers it again.
        Accept(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Convert.ToHexString(QuestPacket.Start(quest).ToArray()) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(quest.CompletionCount, Is.EqualTo(3));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A completion clears the kept times: they belong to the start it ended.
    [Test]
    public void Complete_OfAQuestStartedAgainDropsTheKeptTimes() {
        GameSession session = Login();
        QuestMetadata daily = Data(repeat: 2);
        test.Register(daily);
        Quest quest = test.StartQuest(daily);
        quest.State = QuestState.Completed;
        quest.CompletionCount = 1;
        quest.StartTime = 1700000000;
        quest.EndTime = 1700000600;
        Accept(session);
        Assert.That((quest.LastStartTime, quest.LastEndTime), Is.EqualTo((1700000000L, 1700000600L)));
        quest.Conditions[0].Counter = 1;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(quest.CompletionCount, Is.EqualTo(2));
            Assert.That((quest.LastStartTime, quest.LastEndTime), Is.EqualTo((0L, 0L)));
            Assert.That(quest.EndTime, Is.GreaterThan(1700000600));
        });
    }

    // The accept items go once per completion: the abandon of a quest never completed deletes its row, so the accept
    // after it counted as a first start and gave them again. The client's abandon only warns that the quest's progress
    // resets (s_quest_giveup_warning, UIQuestDialog::GiveUpQuest, uiquestdialog.cpp:1804).
    [Test]
    public void Accept_AfterAnAbandon_GivesTheAcceptItemsOnce() {
        GameSession session = Login();
        test.Register(Data(acceptItem: true));

        Accept(session);
        Assert.That(Held(session), Is.EqualTo(1));
        Abandon(session);
        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.False);
        test.TakeSent();

        Accept(session);
        Abandon(session);
        Accept(session);

        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest), Is.True);
            Assert.That(quest!.State, Is.EqualTo(QuestState.Started));
            Assert.That(Held(session), Is.EqualTo(1));
            Assert.That(test.Errors, Is.Empty);
        });
        // The grant is stored, so a new session (a relog) gives none either.
        using GameStorage.Request db = test.Storage.Context();
        Assert.That(db.GetQuestAcceptReward(test.CharacterId, QuestId)?.CompletionCount, Is.EqualTo(0));
    }

    // A repeat after a completion gives the accept items again (a new completion count); its abandon puts the
    // completion back and the accept after it gives none.
    [Test]
    public void Accept_OfARepeatAfterACompletion_GivesTheAcceptItemsAgain() {
        GameSession session = Login();
        QuestMetadata daily = Data(acceptItem: true, repeat: 2);
        test.Register(daily);
        Accept(session);
        Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest), Is.True);
        Assert.That(Held(session), Is.EqualTo(1));
        quest!.State = QuestState.Completed;
        quest.CompletionCount = 1;
        quest.StartTime = 1700000000;
        quest.EndTime = 1700000600;

        Accept(session);
        Assert.That(Held(session), Is.EqualTo(2));
        Abandon(session);
        Assert.That((quest.State, quest.CompletionCount), Is.EqualTo((QuestState.Completed, 1)));
        Accept(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(Held(session), Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The epic restart deletes the quests, so they start from nothing: their accept items come again, also those of a
    // quest abandoned before it. A quest it keeps stays as it was.
    [Test]
    public void Accept_AfterAnEpicRestart_GivesTheAcceptItemsAgain([Values] bool abandoned, [Values] bool kept) {
        GameSession session = Login();
        test.Register(Data(acceptItem: true));
        Accept(session);
        Assert.That(Held(session), Is.EqualTo(1));
        if (abandoned) {
            Abandon(session);
        }

        session.Quest.ResetEpicQuests(_ => kept);
        Accept(session);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.True);
        Assert.That(Held(session), Is.EqualTo(kept ? 1 : 2));
    }

    // A daily or weekly quest never completed keeps its count of 0, so the count alone would give its accept items
    // only once ever: the next day or week gives them again, once.
    [TestCase(2, 1)]
    [TestCase(3, 8)]
    public void Accept_OfARepeatQuestInItsNextPeriod_GivesTheAcceptItemsAgain(int repeat, int days) {
        GameSession session = Login();
        test.Register(Data(acceptItem: true, repeat: repeat));
        Accept(session);
        Abandon(session);
        Accept(session);
        Abandon(session);
        Assert.That(Held(session), Is.EqualTo(1));

        using (var context = new Ms2Context(test.Options)) {
            context.QuestAcceptReward.Single(grant => grant.OwnerId == test.CharacterId && grant.QuestId == QuestId).GrantTime -= days * 86400;
            context.SaveChanges();
        }
        Accept(session);
        Assert.That(Held(session), Is.EqualTo(2));
        Abandon(session);
        Accept(session);
        Assert.That(Held(session), Is.EqualTo(2));
    }

    // A quest that asks for its own accept item could not be completed once the player had thrown the item away: the
    // start after an abandon gives what is missing of it, and nothing to a player who still holds it.
    [Test]
    public void Accept_AfterAnAbandon_GivesTheNeededItemThePlayerLacks() {
        GameSession session = Login();
        QuestMetadata data = Data();
        test.Register(data with {
            AcceptReward = data.AcceptReward with { EssentialItem = [new QuestMetadataReward.Item(RewardId, 1, 3)] },
            Conditions = [new ConditionMetadata(ConditionType.item_exist, 3, new ConditionMetadata.Parameters(Integers: [RewardId]), null)],
        });
        Accept(session);
        Assert.That(Held(session), Is.EqualTo(3));
        Abandon(session);
        Accept(session);
        Assert.That(Held(session), Is.EqualTo(3));
        Abandon(session);

        Assert.That(session.Item.Inventory.Consume(session.Item.Inventory.Find(RewardId).Single().Uid, 2), Is.True);
        Assert.That(Held(session), Is.EqualTo(1));
        Accept(session);
        Assert.Multiple(() => {
            Assert.That(Held(session), Is.EqualTo(3));
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest), Is.True);
            Assert.That(quest!.Conditions[0].Counter, Is.EqualTo(3));
        });
    }

    private static string Error(QuestError error) => Convert.ToHexString(QuestPacket.Error(error).ToArray());

    private static int Held(GameSession session) => session.Item.Inventory.Find(RewardId).Sum(item => item.Amount);

    // KMS2 order: the quest's completion, the meso, the exp, then the items.
    [Test]
    public void Complete_SendsTheQuestThenMesoExpAndItems() {
        GameSession session = Login();
        Quest quest = Started();
        long meso = session.Currency.Meso;

        Complete(session);

        List<byte[]> sent = test.TakeSent();
        List<SendOp> ops = sent.Select(TestGameSession.Op).ToList();
        Assert.Multiple(() => {
            Assert.That(Convert.ToHexString(sent[0]), Is.EqualTo(Convert.ToHexString(QuestPacket.Complete(quest).ToArray())));
            Assert.That(ops.IndexOf(SendOp.Meso), Is.GreaterThan(0));
            Assert.That(ops.IndexOf(SendOp.ExpUp), Is.GreaterThan(ops.IndexOf(SendOp.Meso)));
            Assert.That(ops.IndexOf(SendOp.ItemInventory), Is.GreaterThan(ops.IndexOf(SendOp.ExpUp)));
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso + 100));
            Assert.That(Held(session), Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A guild quest's relativeMeso (GuildQuest, rewardcontent 1003): the meso of its row at the player's level instead
    // of the fixed money. Without a guild there is no guild bonus. Made-up amounts.
    [Test]
    public void Complete_OfARelativeMesoQuestGivesTheTablesMeso() {
        GameSession session = Login();
        int level = session.Player.Value.Character.Level;
        test.SetTable(new RewardContentTable(
            new Dictionary<int, RewardContentTable.Base> { [1003] = new(1003, MesoTableId: 2, ExpTableId: 0, MesoFactor: 1f, ExpFactor: 0f, ItemTableId: 0, PrestigeExpTableId: 0) },
            new Dictionary<int, RewardContentTable.Item>(), new Dictionary<int, long>(),
            new Dictionary<int, Dictionary<int, long>> { [2] = new() { [level] = 4100 } }, new Dictionary<int, long>()));
        QuestMetadata data = Data();
        Quest quest = test.StartQuest(data with {
            Basic = data.Basic with { Type = QuestType.GuildQuest },
            CompleteReward = data.CompleteReward with { Meso = 0, RelativeMeso = 1003 },
        });
        quest.Conditions[0].Counter = 1;
        long meso = session.Currency.Meso;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso + 4100));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // completeReward menteeCoin pays the mentee token, capped by its max; weddingExp gives a single player nothing
    // and no error.
    [TestCase(0L, 100L)]
    [TestCase(34950L, 35000L)]
    public void Complete_PaysTheMenteeCoin(long held, long expected) {
        GameSession session = Login();
        session.Currency[CurrencyType.MenteeToken] = held;
        QuestMetadata data = Data();
        Quest quest = test.StartQuest(data with { CompleteReward = data.CompleteReward with { MenteeCoin = 100, WeddingExp = 5 } });
        quest.Conditions[0].Counter = 1;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Currency[CurrencyType.MenteeToken], Is.EqualTo(expected));
            Assert.That(session.Marriage.Marriage.ExpHistory, Is.Empty);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The quest that ends a job change row (the awakening): the job, the skill tree to the field (Job 2) after the
    // quest's packet, the job trophies' count and the flag that updates the other players' copy.
    [Test]
    public void Complete_OfTheJobChangeQuestChangesTheJob() {
        GameSession session = Login();
        ProgressionOrderTests.LoadConfig(test, session);
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata> {
            [Job.Newbie] = new(Job.Newbie, Job.Knight, 0, QuestId),
        }));
        Started();
        session.Player.Flag = PlayerObjectFlag.None;
        test.TakeSent();

        Complete(session);

        List<byte[]> sent = test.TakeSent();
        List<SendOp> ops = sent.Select(TestGameSession.Op).ToList();
        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Knight));
            Assert.That(ops.IndexOf(SendOp.Job), Is.GreaterThan(ops.IndexOf(SendOp.Quest)));
            Assert.That(sent.First(packet => TestGameSession.Op(packet) == SendOp.Job)[6], Is.EqualTo(2));
            Assert.That(session.Player.Flag.HasFlag(PlayerObjectFlag.Job), Is.True);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The awakening (Knight to Knight II) keeps the skill tabs: the active tab's points stay on the rank 1 skills, and
    // the awakened tree's skills join at their base level. The tree was rebuilt at its base levels (every rank 1 skill
    // at 0) until the next login. Made-up skill ids.
    [Test]
    public void Complete_OfTheAwakeningQuestKeepsTheTabsPoints() {
        const int rank1Skill = 10100021, awakeningSkill = 10100231;
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        GameSession session = Login();
        ProgressionOrderTests.LoadConfig(test, session);
        test.SetTable(new JobTable(new Dictionary<JobCode, JobTable.Entry> {
            [JobCode.Knight] = new(new JobTable.Tutorial(0, 0, 0, [], [], [], []), new Dictionary<SkillRank, JobTable.Skill[]> {
                [SkillRank.Basic] = [new JobTable.Skill(rank1Skill, [], 10, 1)],
                [SkillRank.Awakening] = [new JobTable.Skill(awakeningSkill, [], 10, 2)],
            }, []),
        }));
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).BaseType!.GetField("Cache", any)!.GetValue(skills)!;
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty)) with { MaxLevel = 10 };
        foreach (int id in new[] { rank1Skill, awakeningSkill }) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(id, (short) 1), new SkillMetadata(id, 1, null, property, null!, null!)]);
        }
        typeof(GameSession).GetField("<SkillMetadata>k__BackingField", any)!.SetValue(session, skills);
        session.Player.Value.Character.Job = Job.Knight;
        var tab = new SkillTab("tab") { Id = 1 };
        tab.Skills[rank1Skill] = 3;
        var book = new SkillBook { ActiveSkillTabId = 1, SkillTabs = [tab] };
        typeof(ConfigManager).GetField(nameof(ConfigManager.Skill), any)!.SetValue(session.Config, new SkillManager(session, book));
        Assert.That(session.Config.Skill.SkillInfo.GetMainSkill(rank1Skill, SkillRank.Basic)!.Level, Is.EqualTo(3));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata> {
            [Job.Knight] = new(Job.Knight, Job.KnightII, 0, QuestId),
        }));
        Started();
        test.TakeSent();

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(session.Player.Value.Character.Job, Is.EqualTo(Job.KnightII));
            Assert.That(session.Config.Skill.SkillInfo.Job, Is.EqualTo(Job.KnightII));
            Assert.That(session.Config.Skill.SkillInfo.GetMainSkill(rank1Skill, SkillRank.Basic)!.Level, Is.EqualTo(3));
            Assert.That(session.Config.Skill.SkillInfo.GetMainSkill(awakeningSkill, SkillRank.Awakening)!.Level, Is.EqualTo(0));
            Assert.That(tab.Skills[rank1Skill], Is.EqualTo(3));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The same request again: the refusal text, and the reward is given once.
    [Test]
    public void Complete_TwiceGivesTheRewardOnce() {
        GameSession session = Login();
        Quest quest = Started();
        long meso = session.Currency.Meso;

        Complete(session);
        test.TakeSent();
        Complete(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            Assert.That(quest.CompletionCount, Is.EqualTo(1));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso + 100));
            Assert.That(Held(session), Is.EqualTo(2));
        });
    }

    // A quest that is not held: the refusal text, nothing given.
    [Test]
    public void Complete_OfAQuestNotAcceptedGivesNothing() {
        GameSession session = Login();
        test.Register(Data());
        long meso = session.Currency.Meso;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.False);
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(0));
        });
    }

    // A quest with an open condition: the refusal text, the quest stays in progress.
    [Test]
    public void Complete_WithAnOpenConditionGivesNothing() {
        GameSession session = Login();
        Quest quest = Started(met: false);
        long meso = session.Currency.Meso;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_consume_fail) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(0));
        });
    }

    // A full bag: the bag's notice alone, nothing given (no meso either), and the quest can still be completed.
    [Test]
    public void Complete_WithAFullBagStaysInProgress() {
        GameSession session = Login(fullBag: true);
        Assert.That(session.Item.Inventory.FreeSlots(InventoryType.Misc), Is.EqualTo(0));
        Quest quest = Started();
        long meso = session.Currency.Meso;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Convert.ToHexString(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory).ToArray()),
            }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(quest.CompletionCount, Is.EqualTo(0));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(0));
        });
    }

    // A dead player: its own text, the quest stays in progress.
    [Test]
    public void Complete_ByADeadPlayerGivesNothing() {
        GameSession session = Login();
        Quest quest = Started();
        long meso = session.Currency.Meso;
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Player, true);

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_fail_complete_by_dead) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(0));
        });
    }

    // An accept starts the quest; the same request again is refused with the text and starts nothing more.
    [Test]
    public void Accept_TwiceStartsTheQuestOnce() {
        GameSession session = Login();
        test.Register(Data(acceptItem: true));

        Accept(session);

        List<SendOp> ops = test.TakeSentOps();
        Assert.That(ops, Has.Member(SendOp.Quest));
        Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest), Is.True);
        Assert.That(quest!.State, Is.EqualTo(QuestState.Started));
        Assert.That(Held(session), Is.EqualTo(1));

        Accept(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_accept_fail) }));
            Assert.That(Held(session), Is.EqualTo(1));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A quest the server does not know, and a quest that is already done: the refusal text.
    [Test]
    public void Accept_OfAnUnknownOrCompletedQuestIsRefused() {
        GameSession session = Login();
        Quest quest = Started();
        quest.State = QuestState.Completed;
        test.Register(Data());

        Accept(session, QuestId + 1);
        Accept(session);

        Assert.Multiple(() => {
            string error = Error(QuestError.s_quest_error_accept_fail);
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { error, error }));
            Assert.That(session.Quest.TryGetQuest(QuestId + 1, out _), Is.False);
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
        });
    }

    // A quest given at an npc that is not in the field: refused.
    [Test]
    public void Accept_WithoutItsNpcIsRefused() {
        GameSession session = Login();
        test.Register(Data() with { RemoteAccept = new QuestRemoteAccept(QuestRemoteType.None, 0) });

        Accept(session);

        Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_accept_fail) }));
        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.False);
    }

    // The accept talk names its npc (cinematiccomponent.cpp:584): only the quest's start npc gives it
    // (CQuestManagerCommon::vfunc_o10_21, commonfiles/questdata.cpp:330), another npc of the field does not.
    [TestCase(Npc, true)]
    [TestCase(Npc + 1, false)]
    public void Accept_AtTheQuestsStartNpcOnly(int npcId, bool expected) {
        GameSession session = Login();
        QuestMetadata data = Data();
        test.Register(data with { Basic = data.Basic with { StartNpc = Npc }, RemoteAccept = new QuestRemoteAccept(QuestRemoteType.None, 0) });
        AddNpc(session, 55, npcId);

        Accept(session, npcObjectId: 55);

        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
            if (!expected) {
                Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_accept_fail) }));
            }
        });
    }

    // A quest of the postbox (usePostbox, NA 40002788 and 60001150) has a start npc that no map has: the client accepts it
    // with npc 0. Any other quest needs its npc.
    [TestCase(true, true)]
    [TestCase(false, false)]
    public void Accept_FromThePostboxWithoutAnNpc(bool usePostbox, bool expected) {
        GameSession session = Login();
        QuestMetadata data = Data();
        test.Register(data with {
            Basic = data.Basic with { StartNpc = Npc, UsePostbox = usePostbox },
            RemoteAccept = new QuestRemoteAccept(QuestRemoteType.None, 0),
        });

        Accept(session, npcObjectId: 0);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
    }

    // A remote accept that names a map (NA 90000660: cinematic, 62000000, the home) is taken on that map only.
    [TestCase(0, true)]
    [TestCase(1, false)]
    public void Accept_OfARemoteQuestOnItsMapOnly(int mapOffset, bool expected) {
        GameSession session = Login();
        QuestMetadata data = Data();
        test.Register(data with {
            Basic = data.Basic with { StartNpc = Npc },
            RemoteAccept = new QuestRemoteAccept(QuestRemoteType.Cinematic, session.Player.Value.Character.MapId + mapOffset),
        });

        Accept(session, npcObjectId: 0);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
    }

    // An alliance mission without a start npc is accepted in the talk the alliance window opens, whose accept button
    // names the officer (KR 91000011: no <start npc>, a quest script). One with a start npc keeps the npc rule.
    [TestCase(0, true)]
    [TestCase(Npc + 1, false)]
    public void Accept_OfAnAllianceMissionInTheOfficersTalk(int startNpc, bool expected) {
        GameSession session = Login();
        QuestMetadata data = Data(type: QuestType.AllianceQuest);
        test.Register(data with { Basic = data.Basic with { StartNpc = startNpc, Alliance = AllianceType.GreenHoods }, RemoteAccept = new QuestRemoteAccept(QuestRemoteType.None, 0) });
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType> { [OfficerKind] = AllianceType.GreenHoods }));
        AddNpc(session, 55, Npc, OfficerKind);

        Accept(session, npcObjectId: 55);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
    }

    private const int OfficerKind = 105;

    // The talk's npc of a mission without a start npc must be an officer of the mission's alliance (the window lists
    // only its npc's alliance's missions); before, any npc or none was taken. A mission of no alliance takes any officer.
    [TestCase(AllianceType.GreenHoods, OfficerKind, 55, true)]
    [TestCase(AllianceType.GreenHoods, OfficerKind + 1, 55, false)]
    [TestCase(AllianceType.GreenHoods, OfficerKind, 0, false)]
    [TestCase(AllianceType.DarkWind, OfficerKind, 55, false)]
    [TestCase(AllianceType.AnyFaction, OfficerKind, 55, true)]
    public void Accept_OfAnAllianceMissionWithoutAStartNpc_NeedsAnOfficerOfItsAlliance(AllianceType alliance, int kind, int npcObjectId, bool expected) {
        GameSession session = Login();
        QuestMetadata data = Data(type: QuestType.AllianceQuest);
        test.Register(data with { Basic = data.Basic with { StartNpc = 0, Alliance = alliance }, RemoteAccept = new QuestRemoteAccept(QuestRemoteType.None, 0) });
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType> { [OfficerKind] = AllianceType.GreenHoods }));
        AddNpc(session, 55, Npc, kind);

        Accept(session, npcObjectId: npcObjectId);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
    }

    // The alliance window's accept (NpcTalk 8 mode 0) starts a mission only in a talk with an officer of its alliance;
    // before, it started one with no talk at all.
    [TestCase(true, AllianceType.GreenHoods, true)]
    [TestCase(true, AllianceType.DarkWind, false)]
    [TestCase(false, AllianceType.GreenHoods, false)]
    public void AllianceWindowAccept_NeedsATalkWithAnOfficerOfItsAlliance(bool inTalk, AllianceType alliance, bool expected) {
        GameSession session = Login();
        QuestMetadata data = Data(type: QuestType.AllianceQuest);
        test.Register(data with { Basic = data.Basic with { StartNpc = 0, Alliance = alliance }, RemoteAccept = new QuestRemoteAccept(QuestRemoteType.None, 0) });
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType> { [OfficerKind] = AllianceType.GreenHoods }));
        if (inTalk) {
            test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
            test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
            session.NpcScript = new NpcScriptManager(session, TalkNpc(Npc, OfficerKind), null, null, NpcTalkType.Talk);
        }

        NpcTalkHandler.HandleAllianceQuest(session, QuestId, 0);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
    }

    // A field mission is accepted on its first progress map or a field whose outdoor parent that map is, nowhere else
    // (CQuestManager::vfunc_1, questmanager_2.cpp:560-569); a mission without a progress map is refused. Without the
    // parent table (an older ingest) the server cannot tell, and accepts.
    [TestCase(2000062, new[] { 2000062, 2000001 }, true, true)]
    [TestCase(2000069, new[] { 2000062 }, true, true)]
    [TestCase(2000001, new[] { 2000062, 2000001 }, true, false)]
    [TestCase(2000062, new int[0], true, false)]
    [TestCase(2000001, new[] { 2000062 }, false, true)]
    public void Accept_FieldMissionOnItsMapOnly(int mapId, int[] progressMaps, bool withParents, bool expected) {
        GameSession session = Login();
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(),
            withParents ? new Dictionary<int, int> { [2000069] = 2000062 } : null));
        test.EnterMap(TestGameSession.Map(mapId));
        QuestMetadata data = Data(type: QuestType.FieldMission);
        test.Register(data with { Basic = data.Basic with { ProgressMaps = progressMaps } });

        Accept(session);

        Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(expected));
    }

    // A start that does not go through the client's accept test (an item's, a script's) is not asked for the map.
    [Test]
    public void FieldMission_StartOffItsMapByItemOrScript() {
        GameSession session = Login();
        test.SetTable(new FieldMetaTable(new Dictionary<int, IReadOnlyList<int>>(), new Dictionary<int, IReadOnlyList<int>>(),
            new Dictionary<int, int>()));
        test.EnterMap(TestGameSession.Map(2000001));
        QuestMetadata data = Data(type: QuestType.FieldMission);
        test.Register(data with { Basic = data.Basic with { ProgressMaps = [2000062] } });

        Assert.That(session.Quest.Start(QuestId), Is.EqualTo(QuestError.none));
    }

    // The quest's own items do not fit: the full-bag text, and the quest is not started.
    [Test]
    public void Accept_WithAFullBagDoesNotStartTheQuest() {
        GameSession session = Login(fullBag: true);
        test.Register(Data(acceptItem: true));

        Accept(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_inventory_full) }));
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.False);
            Assert.That(Held(session), Is.EqualTo(0));
        });
    }

    // A quest scroll whose quest's items do not fit: the full-bag text, and the scroll stays. With room, the quest
    // starts and the scroll is used.
    [TestCase(true)]
    [TestCase(false)]
    public void Scroll_OfAQuestThatDoesNotStartIsKept(bool fullBag) {
        const int scrollId = 40000001;
        ItemMetadata scroll = TestGameSession.Metadata(scrollId, type: 2,
            function: new ItemMetadataFunction(ItemFunction.QuestScroll, "QuestScroll", $"<v questID=\"{QuestId}\" />", false));
        test = new TestGameSession();
        test.Register(scroll);
        Item held = test.Store(scroll);
        GameSession session = Login(fullBag, test);
        test.Register(Data(acceptItem: true));
        Assert.That(session.Item.Inventory.Get(held.Uid), Is.Not.Null);

        new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(held.Uid)));

        List<string> sent = test.TakeSent().Select(Convert.ToHexString).ToList();
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(!fullBag));
            Assert.That(session.Item.Inventory.Get(held.Uid), fullBag ? Is.Not.Null : Is.Null);
            Assert.That(sent.Contains(Error(QuestError.s_quest_error_inventory_full)), Is.EqualTo(fullBag));
            Assert.That(sent.Contains(Convert.ToHexString(ItemUsePacket.QuestScroll(scrollId).ToArray())), Is.EqualTo(!fullBag));
        });
        // A used scroll's row is no longer the character's with no session save (a crash keeps the quest started).
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.That(context.Item.Any(row => row.Id == held.Uid && row.OwnerId == test.CharacterId), Is.EqualTo(fullBag));
    }

    // The scroll's row, taken or lowered, cannot be written: no quest starts and the scroll stays, in memory and in the
    // database, with a quest that has accept items and one that has none. The next use works.
    [TestCase(ItemFunction.QuestScroll, true)]
    [TestCase(ItemFunction.QuestScroll, false)]
    [TestCase(ItemFunction.QuestStart, true)]
    [TestCase(ItemFunction.QuestStart, false)]
    public void ScrollNotStoredTaken_StartsNoQuest(ItemFunction function, bool acceptItem) {
        const int scrollId = 40000003;
        ItemMetadata scroll = TestGameSession.Metadata(scrollId, type: 2, slotMax: 10, function: new ItemMetadataFunction(function,
            function.ToString(), function == ItemFunction.QuestScroll ? $"<v questID=\"{QuestId}\" />" : $"{QuestId},1", false));
        test = new TestGameSession();
        test.Register(scroll);
        Item held = test.Store(scroll, amount: 2);
        GameSession session = Login(false, test);
        test.Register(Data(acceptItem: acceptItem));
        var handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        (bool, int?, int, bool) State() {
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            return (session.Quest.TryGetQuest(QuestId, out _), session.Item.Inventory.Get(held.Uid)?.Amount,
                context.Item.Where(row => row.Id == held.Uid).Select(row => row.Amount).Single(),
                context.Quest.Any(row => row.OwnerId == test.CharacterId && row.Id == QuestId));
        }

        test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>()
            .Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Modified && entry.Entity.ItemId == scrollId);
        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(held.Uid)));
        test.FailSave = null;
        Assert.That(State(), Is.EqualTo((false, (int?) 2, 2, false)));

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(held.Uid)));
        Assert.That(State(), Is.EqualTo((true, (int?) 1, 1, true)));
    }

    // A scroll gives up to 35 quests: all of them are stored in one transaction with the scroll taken. With the last
    // one's row not written, or its item without room, none starts and the scroll stays; the next use starts them all.
    // The in-memory store ignores transactions, so the rows of a refused store are looked at on MySQL only (MS2_TEST_GAME_DB
    // holds the connection string of a scratch game database).
    [TestCase(true)]
    [TestCase(false)]
    public void ScrollOfSeveralQuests_StartsAllOrNone(bool noRoom) {
        const int scrollId = 40000004;
        int[] questIds = [QuestId, QuestId + 1, QuestId + 2];
        ItemMetadata scroll = TestGameSession.Metadata(scrollId, type: 2, slotMax: 10,
            function: new ItemMetadataFunction(ItemFunction.QuestScroll, "QuestScroll", $"<v questID=\"{string.Join(",", questIds)}\" />", false));
        string? mySql = noRoom ? null : Environment.GetEnvironmentVariable("MS2_TEST_GAME_DB");
        test = new TestGameSession(mySql == null ? null : new DbContextOptionsBuilder().UseMySql(mySql, ServerVersion.AutoDetect(mySql)).Options);
        test.Register(scroll);
        Item held = test.Store(scroll, amount: 2);
        GameSession session = Login(noRoom, test);
        foreach (int questId in questIds) {
            test.Register(Data(acceptItem: noRoom && questId == questIds[^1]) with { Id = questId });
        }
        var handler = new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! };
        void Use() => handler.Handle(session, TestGameSession.Packet(writer => writer.WriteLong(held.Uid)));
        (int, int?, int, int) State() {
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            return (questIds.Count(id => session.Quest.TryGetQuest(id, out _)), session.Item.Inventory.Get(held.Uid)?.Amount,
                context.Item.Where(row => row.Id == held.Uid).Select(row => row.Amount).Single(),
                context.Quest.Where(row => row.OwnerId == test.CharacterId).AsEnumerable().Count(row => questIds.Contains(row.Id)));
        }

        if (!noRoom) {
            test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Quest>()
                .Any(entry => entry.State == Microsoft.EntityFrameworkCore.EntityState.Added && entry.Entity.Id == questIds[^1]);
        }
        Use();
        test.FailSave = null;
        Assert.Multiple(() => {
            Assert.That((questIds.Count(id => session.Quest.TryGetQuest(id, out _)), session.Item.Inventory.Get(held.Uid)?.Amount), Is.EqualTo((0, (int?) 2)));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] {
                Error(noRoom ? QuestError.s_quest_error_inventory_full : QuestError.s_quest_error_accept_fail),
            }));
        });
        if (noRoom || mySql != null) {
            Assert.That(State(), Is.EqualTo((0, (int?) 2, 2, 0)));
        }
        if (mySql != null) {
            Use();
            Assert.That(State(), Is.EqualTo((3, (int?) 1, 1, 3)));
        }
    }

    [Test]
    public void ScrollOfSeveralQuests_StartsThemAll() {
        const int scrollId = 40000005;
        int[] questIds = [QuestId, QuestId + 1, QuestId + 2];
        ItemMetadata scroll = TestGameSession.Metadata(scrollId, type: 2, slotMax: 10,
            function: new ItemMetadataFunction(ItemFunction.QuestScroll, "QuestScroll", $"<v questID=\"{string.Join(",", questIds)}\" />", false));
        test = new TestGameSession();
        test.Register(scroll);
        Item held = test.Store(scroll, amount: 2);
        GameSession session = Login(false, test);
        foreach (int questId in questIds) {
            test.Register(Data(acceptItem: true) with { Id = questId });
        }

        new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(held.Uid)));

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(questIds.Count(id => session.Quest.TryGetQuest(id, out _)), Is.EqualTo(3));
            Assert.That(context.Quest.Count(row => row.OwnerId == test.CharacterId), Is.EqualTo(3));
            Assert.That(context.Item.Where(row => row.Id == held.Uid).Select(row => row.Amount).Single(), Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Get(held.Uid)?.Amount, Is.EqualTo(1));
            Assert.That(Held(session), Is.EqualTo(3));
        });
    }

    // A QuestStart item (quest id, level 1) is used once its quest starts, and its row is stored taken with no
    // session save, as the started quest is: a crash keeps neither the item nor a quest without it.
    [TestCase(true)]
    [TestCase(false)]
    public void QuestStartItem_IsStoredTakenWithTheQuest(bool fullBag) {
        const int itemId = 40000002;
        ItemMetadata starter = TestGameSession.Metadata(itemId, type: 2,
            function: new ItemMetadataFunction(ItemFunction.QuestStart, "QuestStart", $"{QuestId},1", false));
        test = new TestGameSession();
        test.Register(starter);
        Item held = test.Store(starter);
        GameSession session = Login(fullBag, test);
        test.Register(Data(acceptItem: true));

        new ItemUseHandler { GameStorage = test.Storage, TableMetadata = test.TableMetadata, BanWordStorage = null! }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteLong(held.Uid)));

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.EqualTo(!fullBag));
            Assert.That(session.Item.Inventory.Get(held.Uid), fullBag ? Is.Not.Null : Is.Null);
            Assert.That(context.Item.Any(row => row.Id == held.Uid && row.OwnerId == test.CharacterId), Is.EqualTo(fullBag));
            // A refused start says why; it said nothing.
            Assert.That(test.TakeSent().Select(Convert.ToHexString).Contains(Error(QuestError.s_quest_error_inventory_full)), Is.EqualTo(fullBag));
        });
    }

    // A forced accept (a map script's) is not refused by a full bag: the quest starts and its item is not lost.
    [Test]
    public void ForcedStart_WithAFullBagStartsTheQuest() {
        GameSession session = Login(fullBag: true);
        test.Register(Data(acceptItem: true));

        QuestError error = session.Quest.Start(QuestId, bypassRequirements: true);

        using Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context();
        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(QuestError.none));
            Assert.That(session.Quest.TryGetQuest(QuestId, out _), Is.True);
            Assert.That(Held(session), Is.EqualTo(0));
            Assert.That(db.GetAllMail(session.CharacterId).SelectMany(mail => mail.Items).Sum(item => item.Id == RewardId ? item.Amount : 0), Is.EqualTo(1));
        });
    }

    // The talk itself is the quest's last condition (talk_in): it is counted before the script is picked, so the
    // same click opens the complete talk (300), not the progress talk.
    [Test]
    public void Talk_CountsTheTalkBeforeThePick() {
        GameSession session = Login();
        test.Register(new ScriptMetadata(QuestId, ScriptType.Quest, new Dictionary<int, ScriptState> {
            [200] = State(200),
            [300] = State(300),
        }));
        QuestMetadata data = Data() with {
            Conditions = [new ConditionMetadata(ConditionType.talk_in, 1, new ConditionMetadata.Parameters(Integers: [Npc]), null)],
        };
        Quest quest = test.StartQuest(data);
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));

        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, 0, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(Npc, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));
        typeof(FieldNpc).GetField(nameof(FieldNpc.SpawnAnimation), any)!.SetValue(npc, "spawn"); // no movement state to play the talk on

        NpcTalkHandler.BeginTalk(session, npc);

        Assert.Multiple(() => {
            Assert.That(quest.Conditions[0].Counter, Is.EqualTo(1));
            Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(300));
        });
    }

    // talk_in's target is the npc script the talk reaches (22200019: target 41, the script whose function collects
    // the item): the talk opens script 40 and its distractor goes to 41. A row with the matching script counts when
    // the talk enters it, one with another script (30) does not, and a row without a target counts the talk once.
    [Test]
    public void Talk_CountsTheNpcScriptTheTalkReaches() {
        const int talker = Npc + 1;
        GameSession session = Login();
        var ask = new CinematicContent("", NpcTalkButton.None, 0, [new CinematicDistractor([41], [])], []);
        var deliver = new CinematicContent("", NpcTalkButton.None, 1, [], []);
        test.Register(new ScriptMetadata(talker, ScriptType.Npc, new Dictionary<int, ScriptState> {
            [40] = new(40, ScriptStateType.Script, true, null, [ask]),
            [41] = new(41, ScriptStateType.Script, false, null, [deliver]),
        }));
        ConditionMetadata TalkIn(int[]? target) => new(ConditionType.talk_in, 1, new ConditionMetadata.Parameters(Integers: [talker]),
            target == null ? null : new ConditionMetadata.Parameters(Integers: target));
        Quest quest = test.StartQuest(Data() with { Conditions = [TalkIn([41]), TalkIn([40]), TalkIn([30]), TalkIn(null)] });
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));

        NpcTalkHandler.BeginTalk(session, TalkNpc(talker));
        Assert.That(Enumerable.Range(0, 4).Select(i => quest.Conditions[i].Counter), Is.EqualTo(new long[] { 0, 1, 0, 1 }));

        Assert.That(session.NpcScript!.Continue(0), Is.True);
        Assert.Multiple(() => {
            Assert.That(session.NpcScript.State?.Id, Is.EqualTo(41));
            Assert.That(Enumerable.Range(0, 4).Select(i => quest.Conditions[i].Counter), Is.EqualTo(new long[] { 1, 1, 0, 1 }));
        });
    }

    // NpcTalk 7 opens a quest's script at the talking npc. The client sends only the quest it has just accepted
    // there or the following quest of one it has just completed there; another quest's talk is refused, as its
    // script's functions run in it. Before, any quest id opened its accept talk (100) at any npc.
    [TestCase("unrelated", null)]
    [TestCase("held", 200)]
    [TestCase("held, completes elsewhere", null)]
    [TestCase("following", 100)]
    [TestCase("following, started", 200)]
    [TestCase("following, starts elsewhere", null)]
    public void QuestTalk_OpensOnlyAQuestOfThisNpc(string kind, int? opened) {
        GameSession session = Login();
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        test.SetServerTable(new ScriptFunctionTable(new Dictionary<int, Dictionary<int, Dictionary<int, ScriptFunctionMetadata>>>()));
        int questId = QuestId;
        switch (kind) {
            case "unrelated":
                questId = QuestId + 1;
                QuestMetadata other = TestGameSession.QuestData(questId);
                test.Register(other with { Basic = other.Basic with { StartNpc = Npc + 1, CompleteNpc = Npc + 1 } });
                break;
            case "held":
                Started(met: false);
                break;
            case "held, completes elsewhere":
                QuestMetadata elsewhere = TestGameSession.QuestData(QuestId + 1);
                questId = QuestId + 1;
                elsewhere = elsewhere with { Basic = elsewhere.Basic with { StartNpc = Npc, CompleteNpc = Npc + 1 } };
                test.Register(elsewhere);
                test.StartQuest(elsewhere);
                break;
            case "following":
            case "following, started":
            case "following, starts elsewhere":
                Started().State = QuestState.Completed;
                questId = QuestId + 1;
                QuestMetadata next = TestGameSession.QuestData(questId);
                next = next with {
                    Basic = next.Basic with { StartNpc = kind == "following, starts elsewhere" ? Npc + 1 : Npc, CompleteNpc = Npc + 1 },
                    Require = next.Require with { Quest = [QuestId] },
                };
                if (kind == "following, started") {
                    // Auto-started on the complete, its condition not met yet.
                    next = next with { Conditions = Data().Conditions };
                    test.Register(next);
                    test.StartQuest(next).Conditions[0].Counter = 0;
                } else {
                    test.Register(next);
                }
                break;
        }
        test.Register(new ScriptMetadata(questId, ScriptType.Quest, new Dictionary<int, ScriptState> {
            [100] = State(100),
            [200] = State(200),
        }));
        session.NpcScript = new NpcScriptManager(session, TalkNpc(Npc), null, null, NpcTalkType.Talk);

        var talk = new NpcTalkHandler { NpcMetadata = null!, ScriptMetadata = null!, ServerTableMetadata = test.ServerTableMetadata };
        talk.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(7);
            writer.WriteInt(questId);
            writer.WriteShort(0);
        }));

        Assert.That(session.NpcScript?.State?.Id, Is.EqualTo(opened));
    }

    // A field npc of the given id with no movement state to play the talk on.
    private static FieldNpc TalkNpc(int id, int kind = 0) {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var basic = new NpcMetadataBasic(0, 0, 0, kind, 0, 0, 0, 1, 0, false, 0, 0, 0, 0, [], [], 0);
        var metadata = new NpcMetadata(id, "npc", "", null!, null!, basic, null!, null!, null!, null!, null!, null!, null, null!);
        var npc = (FieldNpc) RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));
        typeof(Actor<Npc>).GetField("<Value>k__BackingField", any)!.SetValue(npc, new Npc(metadata, null));
        typeof(FieldNpc).GetField(nameof(FieldNpc.SpawnAnimation), any)!.SetValue(npc, "spawn");
        return npc;
    }

    private static ScriptState State(int id) => new(id, ScriptStateType.Quest, false, null, []);

    // The talk of the quest's script at an npc: the progress talk (200) at the complete npc while a condition is
    // open, the complete talk (300) there once all are met, the progress talk elsewhere, none once it is done and
    // the accept talk (100) for a quest that is not held.
    [Test]
    public void Talk_OpensWithTheStateOfTheQuest() {
        GameSession session = Login();
        var script = new ScriptMetadata(QuestId, ScriptType.Quest, new Dictionary<int, ScriptState> {
            [100] = State(100),
            [200] = State(200),
            [201] = State(201),
            [300] = State(300),
        });

        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc)?.Id, Is.EqualTo(100));

        Quest quest = Started(met: false);
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc)?.Id, Is.EqualTo(200));
        quest.Conditions[0].Counter = 1;
        Assert.Multiple(() => {
            Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc)?.Id, Is.EqualTo(300));
            Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc + 1)?.Id, Is.EqualTo(200));
        });
        quest.State = QuestState.Completed;
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc), Is.Null);

        // A script without a state in the range: none, and no exception.
        var bare = new ScriptMetadata(QuestId, ScriptType.Quest, new Dictionary<int, ScriptState> { [100] = State(100) });
        quest.State = QuestState.Started;
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, bare, Npc), Is.Null);
    }

    // The talk for the player's job (jobCondition) opens instead of the tier's first, in its own tier only; a job
    // without one hears the first.
    [Test]
    public void Talk_OpensWithTheTalkOfThePlayersJob() {
        GameSession session = Login();
        var script = new ScriptMetadata(QuestId, ScriptType.Quest, new Dictionary<int, ScriptState> {
            [100] = State(100),
            [101] = State(101) with { JobCondition = JobCode.Knight },
            [102] = State(102) with { JobCondition = JobCode.SoulBinder },
            [200] = State(200),
        });
        session.Player.Value.Character.Job = Job.SoulBinderII;
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc)?.Id, Is.EqualTo(102));
        session.Player.Value.Character.Job = Job.Berserker;
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc)?.Id, Is.EqualTo(100));

        session.Player.Value.Character.Job = Job.SoulBinderII;
        Started(met: false);
        Assert.That(NpcTalkUtil.GetQuestScriptState(session, script, Npc)?.Id, Is.EqualTo(200));
    }

    // A timed quest whose end time has come (a duration that ran out, an event tag whose term is over) gets
    // invalid_date (4) and nothing, as the shared completion check gives it; inside its time it completes.
    [TestCase(30, -10, false)]
    [TestCase(30, -40, true)]
    public void Complete_OfATimedQuestAfterItsEndGivesInvalidDate(int minutes, int startedMinutesAgo, bool expired) {
        GameSession session = Login();
        Quest quest = test.StartQuest(Data() with { Basic = Data().Basic with { DurationMinutes = minutes } });
        quest.Conditions[0].Counter = 1;
        quest.StartTime = DateTimeOffset.UtcNow.AddMinutes(startedMinutesAgo).ToUnixTimeSeconds();
        long meso = session.Currency.Meso;

        Complete(session);

        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            if (expired) {
                Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_invalid_date) }));
            } else {
                Assert.That(Convert.ToHexString(sent[0]), Is.EqualTo(Convert.ToHexString(QuestPacket.Complete(quest).ToArray())));
            }
            Assert.That(quest.State, Is.EqualTo(expired ? QuestState.Started : QuestState.Completed));
            Assert.That(session.Currency.Meso, Is.EqualTo(expired ? meso : meso + 100));
            Assert.That(Held(session), Is.EqualTo(expired ? 0 : 2));
        });
    }

    // The alliance window's completion (NpcTalk 8 mode 2, UIAllianceQuestDialog onAccept) of a held alliance quest
    // with its conditions met: past its end it gets invalid_date and nothing, as Quest 4 gives it; inside its time it
    // completes.
    [TestCase(-10, false)]
    [TestCase(-40, true)]
    public void AllianceWindowComplete_OfAQuestPastItsEndGivesInvalidDate(int startedMinutesAgo, bool expired) {
        GameSession session = Login();
        Quest quest = test.StartQuest(Data(type: QuestType.AllianceQuest) with { Basic = Data(type: QuestType.AllianceQuest).Basic with { DurationMinutes = 30 } });
        quest.Conditions[0].Counter = 1;
        quest.StartTime = DateTimeOffset.UtcNow.AddMinutes(startedMinutesAgo).ToUnixTimeSeconds();
        long meso = session.Currency.Meso;
        // The window is open in a talk with an officer (any alliance's for a quest of none).
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType> { [101] = AllianceType.MapleAlliance }));
        test.SetServerTable(new ScriptConditionTable(new Dictionary<int, Dictionary<int, ScriptConditionMetadata>>()));
        session.NpcScript = new NpcScriptManager(session, TalkNpc(11900004, 101), null, null, NpcTalkType.Dialog);

        NpcTalkHandler.HandleAllianceQuest(session, QuestId, 2);

        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            if (expired) {
                Assert.That(sent.Select(Convert.ToHexString), Is.EqualTo(new[] { Error(QuestError.s_quest_error_invalid_date) }));
            }
            Assert.That(quest.State, Is.EqualTo(expired ? QuestState.Started : QuestState.Completed));
            Assert.That(session.Currency.Meso, Is.EqualTo(expired ? meso : meso + 100));
        });
    }

    // A dead player completing from the alliance window gets Quest 4's texts in its order: consume_fail while the
    // conditions are not done, fail_complete_by_dead once they are; nothing is paid either way.
    [TestCase(0, QuestError.s_quest_error_consume_fail)]
    [TestCase(1, QuestError.s_quest_error_fail_complete_by_dead)]
    public void AllianceWindowComplete_ByADeadPlayer_AnswersAsQuest4(int counter, QuestError error) {
        GameSession session = Login();
        Quest quest = test.StartQuest(Data(type: QuestType.AllianceQuest));
        quest.Conditions[0].Counter = counter;
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(session.Player, true);
        long meso = session.Currency.Meso;

        NpcTalkHandler.HandleAllianceQuest(session, QuestId, 2);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Is.EqualTo(new[] { Error(error) }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
        });
    }

    // The term of an eventTag quest is the term tag of that name (the client's GetEndTime, questdata.cpp:274): a
    // running term completes it, a term that is over gives invalid_date. A QuestTag game event is no term.
    [KmsClientOnly] // term tags: the global client reads a QuestTag event instead
    [TestCase(true, false)]
    [TestCase(false, true)]
    public void Complete_OfAnEventTagQuestNeedsItsTerm(bool live, bool expired) {
        var prepared = new TestGameSession();
        prepared.AddEvent(1, GameEventType.QuestTag, new QuestTag("tag"));
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        prepared.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> {
            [1] = new(1, "tag", now - 3600, live ? now + 3600 : now - 60),
        }));
        GameSession session = Login(prepared: prepared);
        Quest quest = test.StartQuest(Data() with { Basic = Data().Basic with { EventTag = "tag" } });
        quest.Conditions[0].Counter = 1;
        quest.StartTime = DateTimeOffset.UtcNow.AddMinutes(-5).ToUnixTimeSeconds();

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(test.TakeSent().Select(Convert.ToHexString).First() == Error(QuestError.s_quest_error_invalid_date), Is.EqualTo(expired));
            Assert.That(quest.State, Is.EqualTo(expired ? QuestState.Started : QuestState.Completed));
        });
    }

    // An eventTag quest can start only while the term tag of its name runs on the channel (questdata.cpp:358-363), as
    // the client offers it; a live QuestTag game event of that tag does not open it.
    [KmsClientOnly] // term tags: the global client reads a QuestTag event instead
    [TestCase(true, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, false, false)]
    public void CanStart_AnEventTagQuestFollowsItsTermTag(bool termRunning, bool questTagEvent, bool expected) {
        var prepared = new TestGameSession();
        if (questTagEvent) {
            prepared.AddEvent(1, GameEventType.QuestTag, new QuestTag("tag"));
        }
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        prepared.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> {
            [1] = new(1, "tag", now - 3600, termRunning ? now + 3600 : now - 60),
        }));
        GameSession session = Login(prepared: prepared);

        Assert.That(session.Quest.CanStart(Data() with { Basic = Data().Basic with { EventTag = "tag" } }), Is.EqualTo(expected));
    }

    // The channel's GM start of a term opens its eventTag quests; its end closes them.
    [KmsClientOnly] // term tags: the global client reads a QuestTag event instead
    [Test]
    public void CanStart_AGmStartedTermOpensItsQuests() {
        var prepared = new TestGameSession();
        prepared.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> { [1] = new(1, "tag", 1000, 2000) }));
        GameSession session = Login(prepared: prepared);
        QuestMetadata metadata = Data() with { Basic = Data().Basic with { EventTag = "tag" } };
        Assert.That(session.Quest.CanStart(metadata), Is.False);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        session.TermTags.Set(new TermTagTable.Entry(1, "tag", now - 10, now + 600), now);
        Assert.That(session.Quest.CanStart(metadata), Is.True);

        session.TermTags.Set(new TermTagTable.Entry(1, "tag", now - 10, now - 1), now);
        Assert.That(session.Quest.CanStart(metadata), Is.False);
    }

    // An event quest held from an earlier run of its term (started before the running run began) is taken again, in
    // progress or completed and without a repeat: the client offers it when the held start time is not within the
    // term (questdata.cpp:366-369, before the state). One held from this run is not.
    [KmsClientOnly] // term tags: the global client reads a QuestTag event instead
    [TestCase(QuestState.Completed, true, true)]
    [TestCase(QuestState.Started, true, true)]
    [TestCase(QuestState.Completed, false, false)]
    public void Start_AnEventQuestOncePerRunOfItsTerm(QuestState state, bool earlierRun, bool taken) {
        var prepared = new TestGameSession();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        prepared.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> { [1] = new(1, "tag", now - 3600, now + 3600) }));
        GameSession session = Login(prepared: prepared);
        QuestMetadata metadata = Data() with { Basic = Data().Basic with { EventTag = "tag" } };
        test.Register(metadata);
        Quest quest = test.StartQuest(metadata);
        quest.State = state;
        quest.StartTime = earlierRun ? now - 7200 : now - 60;

        QuestError error = session.Quest.Start(QuestId);

        Assert.Multiple(() => {
            Assert.That(error, Is.EqualTo(taken ? QuestError.none : QuestError.s_quest_error_accept_fail));
            Assert.That(quest.State, Is.EqualTo(taken ? QuestState.Started : state));
            Assert.That(quest.StartTime, taken ? Is.AtLeast(now) : Is.EqualTo(now - 60));
        });
    }

    // A held event quest is expired (its completion gives invalid_date) when no term of its tag is known, or when it
    // was started outside the running run (CQuestCommon::GetEndTime gives 0, questdata.cpp:278-284); not when it was
    // started within it. The tag matches the term name in its case, as the client's map does (gamerule.cpp:1323).
    [KmsClientOnly] // term tags: the global client reads a QuestTag event instead
    [TestCase("tag", 60, false)]
    [TestCase("tag", 7200, true)]
    [TestCase("Tag", 60, true)]
    [TestCase("other", 60, true)]
    public void IsExpired_AnEventQuestOutsideItsTerm(string termName, int startedAgo, bool expired) {
        var prepared = new TestGameSession();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        prepared.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> { [1] = new(1, termName, now - 3600, now + 3600) }));
        GameSession session = Login(prepared: prepared);
        Quest quest = test.StartQuest(Data() with { Basic = Data().Basic with { EventTag = "tag" } });
        quest.StartTime = now - startedAgo;

        Assert.That(session.Quest.IsExpired(quest), Is.EqualTo(expired));
    }

    // The global client's rule of an event tag: the running QuestTag event of that tag opens the quest until its end
    // (questdata.cpp:316, 529), a term tag of the name does not.
    [TestCase("tag", 30, true)]
    [TestCase("tag", -1, false)]
    [TestCase("other", 30, false)]
    [TestCase(null, 0, false)]
    public void GlobalEventTag_FollowsTheQuestTagEvent(string? tag, int endsInDays, bool open) {
        GlobalOnly();
        var prepared = new TestGameSession();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        prepared.SetServerTable(new TermTagTable(new Dictionary<int, TermTagTable.Entry> { [1] = new(1, "tag", now - 3600, now + 3600) }));
        if (tag != null) {
            prepared.AddEvent(1, GameEventType.QuestTag, new QuestTag(tag), end: DateTime.Now.AddDays(endsInDays));
        }
        GameSession session = Login(prepared: prepared);
        QuestMetadata metadata = Data() with { Basic = Data().Basic with { EventTag = "tag" } };

        Assert.That(session.Quest.CanStart(metadata), Is.EqualTo(open));

        Quest quest = test.StartQuest(metadata);
        quest.Conditions[0].Counter = 1;
        quest.StartTime = now - 60;
        Assert.That(session.Quest.IsExpired(quest), Is.EqualTo(!open));

        Complete(session);

        Assert.That(quest.State, Is.EqualTo(open ? QuestState.Completed : QuestState.Started));
    }

    // The global client does not test the event's start: a quest completed before the event began is not offered again,
    // and one in progress from then is not expired.
    [Test]
    public void GlobalEventTag_HasNoRunsOfItsOwn() {
        GlobalOnly();
        var prepared = new TestGameSession();
        prepared.AddEvent(1, GameEventType.QuestTag, new QuestTag("tag"), DateTime.Now.AddHours(-1));
        GameSession session = Login(prepared: prepared);
        QuestMetadata metadata = Data() with { Basic = Data().Basic with { EventTag = "tag" } };
        test.Register(metadata);
        Quest quest = test.StartQuest(metadata);
        quest.StartTime = DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeSeconds();

        Assert.That(session.Quest.IsExpired(quest), Is.False);
        quest.State = QuestState.Completed;
        Assert.Multiple(() => {
            Assert.That(session.Quest.HeldFromAnotherTerm(quest), Is.False);
            Assert.That(session.Quest.Start(QuestId), Is.EqualTo(QuestError.s_quest_error_accept_fail));
        });
    }

    // The third int of a completion is the reward the global client's player chose. No quest has such a choice, so the
    // number gives nothing: the completion pays the quest's own reward, once.
    [TestCase(0)]
    [TestCase(RewardId)]
    [TestCase(-1)]
    public void Complete_PaysNoChosenItem(int chosen) {
        GameSession session = Login();
        Quest quest = Started();
        int before = Held(session);
        for (int i = 0; i < 2; i++) {
            handler.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(4);
                writer.WriteInt(QuestId);
                writer.WriteInt(0);
                writer.WriteInt(chosen);
            }));
        }

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(Held(session) - before, Is.EqualTo(quest.Metadata.CompleteReward.EssentialItem.Where(item => item.Id == RewardId).Sum(item => item.Amount)));
        });
    }

    // A reward list with the one row "code 0" is an empty list (the global quests write it to take a reward away).
    [Test]
    public void Complete_ARewardRowWithoutAnItemGivesNone() {
        GameSession session = Login();
        Quest quest = test.StartQuest(Data() with {
            CompleteReward = Data().CompleteReward with {
                EssentialItem = [new QuestMetadataReward.Item(0, 0, 0)], EssentialJobItem = [new QuestMetadataReward.Item(0, 0, 0)],
            },
        });
        quest.Conditions[0].Counter = 1;

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(Held(session), Is.EqualTo(0));
            Assert.That(test.TakeSentOps(), Has.None.EqualTo(SendOp.ItemInventory));
        });
    }

    // The global client asks for its own starts with an empty list too.
    [Test]
    public void AddExplorationQuests_WithAnEmptyListDoesNothing() {
        GameSession session = Login();

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(8);
            writer.WriteInt(0);
        }));

        Assert.That(test.TakeSent(), Is.Empty);
    }

    private static void GlobalOnly() {
        if (!ClientVersion.IsGms2) {
            Assert.Ignore("CLIENT_VERSION=12 needed");
        }
    }

    // Quest 26 (the world map's exploration reward): the round's item, "id,grade,count" of fieldMission.xml as the
    // client reads it (ItemEntity), is given in its count, once, after that many field missions are completed.
    // Made-up round and count.
    [TestCase(5, 10)]
    [TestCase(4, 0)]
    public void FieldMission_GivesTheRoundsItemCount(int completed, int expected) {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [5] = new(5, new ItemComponent(RewardId, 1, 10, ItemTag.None), 0),
        }));
        for (int i = 0; i < completed; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }

        for (int i = 0; i < 2; i++) {
            handler.Handle(session, TestGameSession.Packet(writer => {
                writer.WriteByte(26);
                writer.WriteInt(5);
            }));
        }

        Assert.Multiple(() => {
            Assert.That(Held(session), Is.EqualTo(expected));
            Assert.That(session.Config.ExplorationProgress, Is.EqualTo(expected > 0 ? 5 : 0));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The round and its stat points are stored before its item is given: a crash after the item cannot leave the
    // round unclaimed in the database. Before, the progress stayed in memory until the next save.
    [Test]
    public void FieldMission_TheRoundIsStoredWithItsItem() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [5] = new(5, new ItemComponent(RewardId, 1, 10, ItemTag.None), 2),
        }));
        for (int i = 0; i < 5; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(5);
        }));

        Assert.Multiple(() => {
            Assert.That(Held(session), Is.EqualTo(10));
            Assert.That(StoredExploration(session), Is.EqualTo(5));
            Assert.That(ExplorationPoints(session.Config), Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A save that fails gives nothing: no item, no stat points, the round still to claim.
    [Test]
    public void FieldMission_AFailedSaveGivesNothing() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [5] = new(5, new ItemComponent(RewardId, 1, 10, ItemTag.None), 2),
        }));
        for (int i = 0; i < 5; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }
        int points = ExplorationPoints(session.Config);
        test.FailSave = _ => true;

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(5);
        }));
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(Held(session), Is.EqualTo(0));
            Assert.That(session.Config.ExplorationProgress, Is.EqualTo(0));
            Assert.That(StoredExploration(session), Is.EqualTo(0));
            Assert.That(ExplorationPoints(session.Config), Is.EqualTo(points));
        });
    }

    // KR kr_fieldmission.xml rounds 5 (an item) and 10: the client claims the round after the last one claimed
    // (CQuestManager::GetNextRound), so with 10 missions completed a claim of round 10 before round 5 gives
    // nothing; then 5 and 10 each give theirs. Made-up items.
    [Test]
    public void FieldMission_TakesOnlyTheNextRound() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [10] = new(10, new ItemComponent(RewardId, 1, 3, ItemTag.None), 0),
            [5] = new(5, new ItemComponent(RewardId, 1, 1, ItemTag.None), 0),
        }));
        for (int i = 0; i < 10; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }
        void Claim(int round) => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(round);
        }));

        Claim(10);
        Assert.That((Held(session), session.Config.ExplorationProgress), Is.EqualTo((0, 0)));
        Claim(5);
        Assert.That((Held(session), session.Config.ExplorationProgress), Is.EqualTo((1, 5)));
        Claim(10);
        Assert.That((Held(session), session.Config.ExplorationProgress), Is.EqualTo((4, 10)));
        Assert.That(test.Errors, Is.Empty);
    }

    // A claimed round that is no longer a table round (here 7, between KR rounds 5 and 10): the client's
    // CFieldMissionTable::GetNextRound finds no round after it and sends none, so a claim of 10 gives nothing.
    [Test]
    public void FieldMission_AfterAClaimedRoundOutsideTheTableTakesNone() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [10] = new(10, new ItemComponent(RewardId, 1, 3, ItemTag.None), 0),
            [5] = new(5, new ItemComponent(RewardId, 1, 1, ItemTag.None), 0),
        }));
        for (int i = 0; i < 10; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }
        session.Config.ExplorationProgress = 7;

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(10);
        }));

        Assert.Multiple(() => {
            Assert.That((Held(session), session.Config.ExplorationProgress), Is.EqualTo((0, 7)));
            Assert.That(QuestRules.NextFieldMissionRound([10, 5], 0), Is.EqualTo(5));
            Assert.That(QuestRules.NextFieldMissionRound([10, 5], 5), Is.EqualTo(10));
            Assert.That(QuestRules.NextFieldMissionRound([10, 5], 10), Is.EqualTo(0));
            Assert.That(QuestRules.NextFieldMissionRound([], 0), Is.EqualTo(0));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // fieldMission.xml read as CFieldMissionTable::Load reads it. Synthetic rows (KR has no skillPoint round): a
    // skillPoint round with subJobLevel 1 gives awakening points, with none base job points; a round of another type
    // stays a round with no reward; the type is matched in any case; a later row of the same round replaces it.
    [Test]
    public void FieldMission_ReadsEveryRoundAsTheClient() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
                <round mission="5" type="item" value="20000028,1,10" />
                <round mission="10" type="statPoint" value="3" />
                <round mission="15" type="skillPoint" value="2" subJobLevel="1" />
                <round mission="20" type="SKILLPOINT" value="4" />
                <round mission="25" type="gold" value="7" />
                <round mission="30" type="statPoint" value="1" />
                <round mission="30" type="skillPoint" value="1" subJobLevel="2" />
            </ms2>
            """);

        Dictionary<int, FieldMissionTable.Entry> rows = Maple2.File.Ingest.Mapper.TableMapper.ReadFieldMissions(document);

        Assert.That(rows.Keys.Order(), Is.EqualTo(new[] { 5, 10, 15, 20, 25, 30 }));
        Assert.Multiple(() => {
            Assert.That(rows[5], Is.EqualTo(new FieldMissionTable.Entry(5, new ItemComponent(20000028, 1, 10, ItemTag.None), 0)));
            Assert.That(rows[10], Is.EqualTo(new FieldMissionTable.Entry(10, null, 3)));
            Assert.That(rows[15], Is.EqualTo(new FieldMissionTable.Entry(15, null, 0, 2, 1)));
            Assert.That(rows[20], Is.EqualTo(new FieldMissionTable.Entry(20, null, 0, 4, 0)));
            Assert.That(rows[25], Is.EqualTo(new FieldMissionTable.Entry(25, null, 0)));
            Assert.That(rows[30], Is.EqualTo(new FieldMissionTable.Entry(30, null, 0, 1, 0)));
        });
    }

    // The item value as the client splits it (Tokenize skips empty tokens, ItemEntity defaults rarity and amount to
    // 1, a fourth token is ignored) and every number as sscanf %d / _wtoi reads it (leading digits; none is 0).
    [Test]
    public void FieldMission_ReadsNumbersAsTheClient() {
        var document = new System.Xml.XmlDocument();
        document.LoadXml("""
            <ms2>
                <round mission="5" type="item" value="20000028" />
                <round mission="10" type="item" value="20000028,3" />
                <round mission="15" type="item" value="20000028,,4,5" />
                <round mission="20" type="item" value=",20000028, 2,7abc," />
                <round mission="25" type="item" value="" />
                <round mission="30abc" type="statPoint" value="3abc" />
                <round mission=" 35" type="skillPoint" value="3.5" subJobLevel="1x" />
                <round mission="40" type="skillPoint" value="x" subJobLevel="-1" />
                <round mission="45" type="statPoint" value="99999999999" />
            </ms2>
            """);

        Dictionary<int, FieldMissionTable.Entry> rows = Maple2.File.Ingest.Mapper.TableMapper.ReadFieldMissions(document);

        Assert.That(rows.Keys.Order(), Is.EqualTo(new[] { 5, 10, 15, 20, 25, 30, 35, 40, 45 }));
        Assert.Multiple(() => {
            Assert.That(rows[5].Item, Is.EqualTo(new ItemComponent(20000028, 1, 1, ItemTag.None)));
            Assert.That(rows[10].Item, Is.EqualTo(new ItemComponent(20000028, 3, 1, ItemTag.None)));
            Assert.That(rows[15].Item, Is.EqualTo(new ItemComponent(20000028, 4, 5, ItemTag.None)));
            Assert.That(rows[20].Item, Is.EqualTo(new ItemComponent(20000028, 2, 7, ItemTag.None)));
            Assert.That(rows[25], Is.EqualTo(new FieldMissionTable.Entry(25, null, 0)));
            Assert.That(rows[30], Is.EqualTo(new FieldMissionTable.Entry(30, null, 3)));
            Assert.That(rows[35], Is.EqualTo(new FieldMissionTable.Entry(35, null, 0, 3, 1)));
            Assert.That(rows[40], Is.EqualTo(new FieldMissionTable.Entry(40, null, 0, 0, 0)));
            Assert.That(rows[45], Is.EqualTo(new FieldMissionTable.Entry(45, null, int.MaxValue)));
        });
    }

    // A skillPoint round gives its points to its job rank, stored with the round, and the sources packet goes out
    // once the round is stored. A round with no reward after it is still claimed, so the next round is taken too.
    [Test]
    public void FieldMission_ASkillPointRoundGivesItsPoints() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [5] = new(5, null, 0, 2, 1),
            [10] = new(10, null, 0),
            [15] = new(15, null, 0, 3, 0),
        }));
        for (int i = 0; i < 15; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }
        test.TakeSent();
        void Claim(int round) => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(round);
        }));

        Claim(5);
        Assert.That(test.TakeSent().Count(p => TestGameSession.Op(p) == SendOp.SkillPoint), Is.EqualTo(1));
        Claim(10);
        Claim(15);

        Assert.Multiple(() => {
            Assert.That(session.Config.ExplorationProgress, Is.EqualTo(15));
            Assert.That(ExplorationSkillPoints(session.Config), Is.EqualTo(new[] { 3, 2 }));
            using GameStorage.Request db = test.Storage.Context();
            Assert.That(ExplorationSkillPoints(new ConfigManager(db, session)), Is.EqualTo(new[] { 3, 2 }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A save that fails gives no skill points either and sends no sources packet; the round stays to claim.
    [Test]
    public void FieldMission_AFailedSaveGivesNoSkillPoints() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [5] = new(5, null, 0, 2, 1),
        }));
        for (int i = 0; i < 5; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }
        test.TakeSent();
        test.FailSave = _ => true;

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(5);
        }));
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(session.Config.ExplorationProgress, Is.EqualTo(0));
            Assert.That(ExplorationSkillPoints(session.Config), Is.EqualTo(new[] { 0, 0 }));
            Assert.That(test.TakeSent().Count(p => TestGameSession.Op(p) == SendOp.SkillPoint), Is.EqualTo(0));
        });
    }

    // Quest 13 for KR 10002813: gotoDungeon state 1, no room, gotoInstanceID 1100001, whose one map in
    // instancefield.xml is 2010055. With a condition open the player moves there; with every condition met (kind 1
    // wants one open) nothing happens.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void GoToDungeon_InstanceOnlyRowMovesToTheInstanceMap(bool met, bool moves) {
        GameSession session = Login();
        test.SetServerTable(new InstanceFieldTable(new Dictionary<int, InstanceFieldMetadata> {
            [2010055] = new(2010055, InstanceType.none, 1100001, false, 0, true, 0, 0, 0, 0),
        }));
        Quest quest = test.StartQuest(Data() with { GoToDungeon = new QuestMetadataGoToDungeon((QuestState) 1, 0, 1100001) });
        quest.Conditions[0].Counter = met ? 1 : 0;

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(13);
            writer.WriteInt(QuestId);
        }));

        Assert.That(test.World.Moves.Select(move => move.MapId), Is.EqualTo(moves ? new[] { 2010055 } : Array.Empty<int>()));
    }

    // A started quest of the KR row's type with this complete reward, its one condition met.
    private Quest StartedWith(QuestType type, Func<QuestMetadataReward, QuestMetadataReward> reward, AllianceType alliance = AllianceType.AnyFaction,
                              int rank = 5) {
        QuestMetadata data = Data();
        Quest quest = test.StartQuest(data with {
            Basic = data.Basic with { Type = type, Alliance = alliance, Rank = rank },
            CompleteReward = reward(data.CompleteReward),
        });
        quest.Conditions[0].Counter = 1;
        return quest;
    }

    // KR 10002660 (a world quest): completeReward lu 1, the rue (a made-up cap).
    [Test]
    public void Complete_PaysTheRue() {
        GameSession session = Login();
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { LuTokenMax = 30000 });
        long rue = session.Currency[CurrencyType.Rue];
        Quest quest = StartedWith(QuestType.WorldQuest, reward => reward with { Rue = 1 });

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Currency[CurrencyType.Rue], Is.EqualTo(rue + 1));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // KR 70200001 (a daily mission): completeReward missionPoint 30 counts 30 on the mission point rows (70900001).
    [Test]
    public void Complete_CountsTheMissionPoints() {
        GameSession session = Login();
        Quest points = test.StartQuest(TestGameSession.QuestData(70900001, QuestType.DailyMission) with {
            Conditions = [new ConditionMetadata(ConditionType.mission_point, 100, null, null)],
        });
        Quest quest = StartedWith(QuestType.DailyMission, reward => reward with { MissionPoint = 30 });

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(points.Conditions[0].Counter, Is.EqualTo(30));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // KR 73000001 (a guild quest): completeReward guildCoin 8, the guild coin item; without a guild no bonus.
    [Test]
    public void Complete_GivesTheGuildCoin() {
        var prepared = new TestGameSession();
        prepared.Register(TestGameSession.Metadata(Constant.GuildCoinId));
        GameSession session = Login(prepared: prepared);
        Quest quest = StartedWith(QuestType.GuildQuest, reward => reward with { GuildCoin = 8 });

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Item.Inventory.Find(Constant.GuildCoinId).Sum(item => item.Amount), Is.EqualTo(8));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The quest's guild coin is raised by the player's GuildCoin rate (+50%: 8 -> 12).
    [Test]
    public void Complete_GuildCoinRate_RaisesTheGuildCoin() {
        var prepared = new TestGameSession();
        prepared.Register(TestGameSession.Metadata(Constant.GuildCoinId));
        GameSession session = Login(prepared: prepared);
        session.Player.Stats.Values[SpecialAttribute.GuildCoin].AddTotal(500);
        StartedWith(QuestType.GuildQuest, reward => reward with { GuildCoin = 8 });

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Find(Constant.GuildCoinId).Sum(item => item.Amount), Is.EqualTo(12));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // KR 10001172: essentialJobItem lists a weapon of each job (rarity 3); the player gets the ones recommended to its
    // job. 13000020 recommends the newbie (JobCode 1), 13200072 the knight (10), 13100069 the thief (70). The client
    // takes the newbie as a knight (ItemLimit::IsJobRecommended), so the test's newbie gets the knight's weapon and
    // the row of job 1 goes to nobody.
    [Test]
    public void Complete_GivesTheJobItemsOfThePlayersJob() {
        var prepared = new TestGameSession();
        foreach ((int id, JobCode job) in new[] { (13000020, JobCode.Newbie), (13200072, JobCode.Knight), (13100069, JobCode.Thief) }) {
            ItemMetadata metadata = TestGameSession.Metadata(id);
            prepared.Register(metadata with { Limit = metadata.Limit with { JobRecommends = [job] } });
        }
        GameSession session = Login(prepared: prepared);
        Assume.That(session.Player.Value.Character.Job, Is.EqualTo(Job.Newbie));
        Quest quest = StartedWith(QuestType.EpicQuest, reward => reward with {
            EssentialJobItem = [new QuestMetadataReward.Item(13000020, 3, 1), new QuestMetadataReward.Item(13100069, 3, 1),
                new QuestMetadataReward.Item(13200072, 3, 1)],
        });

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Item.Inventory.Find(13200072).Sum(item => item.Amount), Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Find(13200072).Single().Rarity, Is.EqualTo(3));
            Assert.That(session.Item.Inventory.Find(13000020), Is.Empty);
            Assert.That(session.Item.Inventory.Find(13100069), Is.Empty);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // KR 91000080 (an alliance quest of the Kritias Maple Alliance, rank S 0): completeReward useMainFamePoint 1 adds
    // the Lua fame points of the later alliances' table, 230, to the alliance and sends them.
    [Test]
    public void Complete_AddsTheAlliancesFame() {
        GameSession session = Login();
        Quest quest = StartedWith(QuestType.AllianceQuest, reward => reward with { UseMainFamePoint = 1 }, AllianceType.KritiasMapleAlliance, rank: 0);

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Player.Value.Unlock.FamePoints[AllianceType.KritiasMapleAlliance], Is.EqualTo(230));
            Assert.That(test.TakeSent().Select(Convert.ToHexString),
                Has.Member(Convert.ToHexString(UserEnvPacket.FamePoint(AllianceType.KritiasMapleAlliance, 230).ToArray())));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // KR 50000001 (a wedding mission): completeReward weddingExp 5 adds the completing partner's entry of 5 to the
    // marriage's exp log, and the player's marriage is read again with it.
    [Test]
    public void Complete_AddsTheWeddingMissionExp() {
        GameSession session = Login();
        using (GameStorage.Request db = test.Storage.Context()) {
            Account account = db.CreateAccount(new Account { Username = "partner" }, "pw");
            var partner = new Character { AccountId = account.Id, Name = "partner", Mastery = new Mastery() };
            partner.ReturnMaps.Push(2000062);
            long partnerId = db.CreateCharacter(partner)!.Id;
            Marriage marriage = db.CreateMarriage(test.CharacterId, partnerId)!;
            Assert.That(db.SetMarried(marriage.Id, DateTime.Now), Is.True);
            session.Marriage.Marriage = db.GetMarriage(test.CharacterId)!;
        }
        Quest quest = StartedWith(QuestType.WeddingMission, reward => reward with { WeddingExp = 5 });

        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Marriage.Marriage.ExpHistory.Select(exp => exp.Amount), Is.EqualTo(new[] { 5L }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    private void Dispatch(GameSession session, short kind) {
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(20);
            writer.WriteInt(QuestId);
            writer.WriteShort(kind);
        }));
    }

    private QuestMetadata Dispatching(QuestDispatchType type, int mapId, int portalId) {
        // The test's field is one the played client does not have, so the move stops in PrepareField.
        test.AddMap(TestGameSession.Map(mapId, notInPlayedClient: true) with {
            Limit = new MapMetadataLimit(0, 0, 0, 0, [], false, false, false, false, false, false, false),
        });
        return Data() with { Dispatch = new QuestDispatch(type, mapId, portalId, 0) };
    }

    // The move's last packet (after the not-in-the-played-client line), or null when nothing was sent.
    private string? Moved() => test.TakeSent().Select(Convert.ToHexString).LastOrDefault();

    private static readonly string MoveError = Convert.ToHexString(FieldEnterPacket.Error(MigrationError.s_move_err_default).ToArray());

    // KR 50101010 (dispatch type monologueComplete, field 52100109, portal 1): the client's box after the
    // completion sends Quest 20 with kind 4 and moves the player once (to the move error, see Dispatching). A second send, or a kind 3, does nothing.
    [Test]
    public void Dispatch_AfterAMonologueCompleteMovesOnce() {
        GameSession session = Login();
        QuestMetadata data = Dispatching(QuestDispatchType.MonologueComplete, 52100109, 1);
        test.Register(data);
        Quest quest = test.StartQuest(data);
        quest.Conditions[0].Counter = 1;
        Complete(session);
        Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
        test.TakeSent();

        Dispatch(session, 3);
        Assert.That(Moved(), Is.Null);
        Dispatch(session, 4);
        Assert.That(Moved(), Is.EqualTo(MoveError));
        Dispatch(session, 4);
        Assert.That(Moved(), Is.Null);
    }

    // KR 50100010 (monologueAccept, field 2000062, portal 10): the box after the start sends kind 3. Before the
    // start, or with another kind, nothing moves.
    [TestCase((short) 3, true)]
    [TestCase((short) 4, false)]
    [TestCase((short) 0, false)]
    public void Dispatch_AfterAMonologueAcceptStart(short kind, bool moves) {
        GameSession session = Login();
        test.Register(Dispatching(QuestDispatchType.MonologueAccept, 2000062, 10));
        Dispatch(session, 3);
        Assert.That(test.TakeSent(), Is.Empty);
        Accept(session);
        Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest) && quest.State == QuestState.Started, Is.True);
        test.TakeSent();

        Dispatch(session, kind);

        Assert.That(Moved(), Is.EqualTo(moves ? MoveError : null));
    }

    // The ops sent since the last take, in order.
    private List<SendOp> SentOps() => test.TakeSent().Select(TestGameSession.Op).ToList();

    // KR 50100090 (directAccept, 52010068 portal 6001): the start moves the player itself, right after the start
    // packet (KMS2: Quest 2, then the map's RequestFieldEnter, for 91000020 to 91000026); the client shows no box
    // (it reads directAccept as 1, FUN_140751330, commonfiles/questdata.cpp:2758), and a box answer or the
    // completion moves nothing more.
    [Test]
    public void DirectAccept_TheStartMovesThePlayerOnce() {
        GameSession session = Login();
        QuestMetadata data = Dispatching(QuestDispatchType.DirectAccept, 52010068, 6001);
        test.Register(data with { Conditions = [] });

        Accept(session);

        List<byte[]> sent = test.TakeSent();
        List<string> hex = sent.Select(Convert.ToHexString).ToList();
        int start = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.Quest && packet[2] == 2);
        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest) && quest.State == QuestState.Started, Is.True);
            Assert.That(start, Is.GreaterThanOrEqualTo(0));
            Assert.That(hex.LastOrDefault(), Is.EqualTo(MoveError));
            Assert.That(hex.Count(packet => packet == MoveError), Is.EqualTo(1));
        });

        Dispatch(session, 3);
        Dispatch(session, 1);
        Assert.That(Moved(), Is.Null);
        Complete(session);
        Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? done) && done.State == QuestState.Completed, Is.True);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Not.Contain(MoveError));
    }

    // KR 10003467 (directAccept to 52100404, from 02000487): the start's move keeps the field and spot it left, and
    // 52100404's contents guide portal 1 (no target map) leads back there. 52100404 names itself as its return field,
    // so the return field alone led into 52100404 again.
    [TestCase(QuestDispatchType.DirectAccept)]
    [TestCase(QuestDispatchType.DirectComplete)]
    public void ADispatch_IsLeftByTheGuidePortalToWhereItCameFrom(QuestDispatchType type) {
        GameSession session = Login();
        var limit = new MapMetadataLimit(0, 0, 0, 0, [], true, true, true, true, true, true, true);
        MapMetadata guideMap = TestGameSession.Map(52100404) with {
            Property = TestGameSession.Map(52100404).Property with { EnterReturnId = 52100404 }, Limit = limit,
        };
        MapMetadata originMap = TestGameSession.Map(2000487) with {
            Property = TestGameSession.Map(2000487).Property with { EnterReturnId = 2000487 }, Limit = limit,
        };
        test.AddMap(guideMap, originMap);
        test.Register(Data() with { Dispatch = new QuestDispatch(type, 52100404, 0, 0) });
        test.EnterMap(guideMap);
        FieldManager guide = session.Field!;
        test.EnterMap(originMap);
        FieldManager origin = session.Field!;
        Game.QuestConditionWiringTests.SetSkills(test);
        Game.QuestConditionWiringTests.ReadyFieldChange(test, guide);
        session.Player.Value.Character.ReturnMaps.Push(2000487);
        var spot = new Vector3(1234, -567, 1800);
        session.Player.Position = spot;

        Accept(session);
        if (type == QuestDispatchType.DirectComplete) {
            session.Quest.TryGetQuest(QuestId, out Quest? quest);
            quest!.Conditions[0].Counter = 1;
            Complete(session);
        }
        Assert.That(session.Field, Is.SameAs(guide));
        Assert.That(session.Player.Value.Character.ReturnMaps.Peek(), Is.EqualTo(52100404));

        Game.QuestConditionWiringTests.ReadyFieldChange(test, origin);
        guide.SpawnPortal(new Portal(1, 0, 0, PortalType.ContentsGuide, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, true, true, true));
        Assert.That(guide.UsePortal(session, 1, ""), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Field, Is.SameAs(origin));
            Assert.That(session.Player.Position, Is.EqualTo(spot));
        });
    }

    // KR 50100100 (directComplete, 52000185 portal 6001): the start moves nothing; the completion moves the player
    // once, after its rewards (KMS2 40002790: Quest 4, the reward packets, then GameToGame).
    [Test]
    public void DirectComplete_TheCompletionMovesAfterItsRewards() {
        GameSession session = Login();
        test.Register(Dispatching(QuestDispatchType.DirectComplete, 52000185, 6001));
        Accept(session);
        Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Not.Contain(MoveError));
        session.Quest.TryGetQuest(QuestId, out Quest? quest);
        quest!.Conditions[0].Counter = 1;

        Complete(session);

        List<byte[]> sent = test.TakeSent();
        List<string> hex = sent.Select(Convert.ToHexString).ToList();
        int complete = sent.FindIndex(packet => TestGameSession.Op(packet) == SendOp.Quest && packet[2] == 4);
        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(complete, Is.GreaterThanOrEqualTo(0));
            Assert.That(hex.LastOrDefault(), Is.EqualTo(MoveError));
            Assert.That(hex.Count(packet => packet == MoveError), Is.EqualTo(1));
            Assert.That(hex.IndexOf(MoveError), Is.GreaterThan(complete));
        });
        Dispatch(session, 4);
        Dispatch(session, 2);
        Assert.That(Moved(), Is.Null);
    }

    // KR 10003474 (directComplete to 52100403): the data has no field for that map (its field row is empty), so the
    // move cannot be made. The quest still starts and completes with its rewards, nothing moves and no error box is
    // sent; a dispatch map the data has moves the player as before.
    [TestCase(QuestDispatchType.DirectAccept, false)]
    [TestCase(QuestDispatchType.DirectAccept, true)]
    [TestCase(QuestDispatchType.DirectComplete, false)]
    [TestCase(QuestDispatchType.DirectComplete, true)]
    public void DirectDispatch_ToAMapTheDataLacks_SkipsTheMoveAndKeepsTheQuest(QuestDispatchType type, bool mapKnown) {
        GameSession session = Login();
        QuestMetadata data = mapKnown
            ? Dispatching(type, 52100403, 0)
            : Data() with { Dispatch = new QuestDispatch(type, 52100403, 0, 0) };
        test.Register(data);

        Accept(session);
        Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest) && quest.State == QuestState.Started, Is.True);
        if (type == QuestDispatchType.DirectComplete) {
            quest!.Conditions[0].Counter = 1;
            test.TakeSent();
            Complete(session);
        }

        List<byte[]> sent = test.TakeSent();
        List<string> hex = sent.Select(Convert.ToHexString).ToList();
        int moves = hex.Count(packet => packet == MoveError);
        Assert.Multiple(() => {
            Assert.That(quest!.State, Is.EqualTo(type == QuestDispatchType.DirectComplete ? QuestState.Completed : QuestState.Started));
            Assert.That(moves, Is.EqualTo(mapKnown ? 1 : 0));
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(session.Field, Is.Null.Or.Property("MapId").Not.EqualTo(52100403));
        });
    }

    // From a dungeon the move goes to another server: the World is asked for the dispatch map and its portal; portal 0
    // names none (-1), and the map's spawn point takes the player, where KMS2 placed them (91000020 to 2000062 portal 0).
    [TestCase(QuestDispatchType.DirectAccept, 0, -1)]
    [TestCase(QuestDispatchType.DirectAccept, 6001, 6001)]
    [TestCase(QuestDispatchType.DirectComplete, 0, -1)]
    [TestCase(QuestDispatchType.DirectComplete, 1, 1)]
    public void DirectDispatch_FromADungeon_AsksTheWorldForTheMapAndPortal(QuestDispatchType type, int portalId, int expected) {
        GameSession session = Login();
        test.AddMap(TestGameSession.Map(52000188) with { Limit = (MapMetadataLimit) RuntimeHelpers.GetUninitializedObject(typeof(MapMetadataLimit)) });
        test.Register(Data() with { Dispatch = new QuestDispatch(type, 52000188, portalId, 0) });
        test.EnterMovingOut(TestGameSession.Map(2020001));

        Accept(session);
        if (type == QuestDispatchType.DirectComplete) {
            Assert.That(test.World.Moves, Is.Empty);
            session.Quest.TryGetQuest(QuestId, out Quest? quest);
            quest!.Conditions[0].Counter = 1;
            Complete(session);
        }

        Assert.That(test.World.Moves, Has.Count.EqualTo(1));
        Assert.Multiple(() => {
            Assert.That(test.World.Moves[0].MapId, Is.EqualTo(52000188));
            Assert.That(test.World.Moves[0].PortalId, Is.EqualTo(expected));
        });
    }

    // In the dispatch map itself the player is not sent into the map again (no field change), as a trigger's
    // move_user to its own map: placed at the portal when the map has it, else left where they stand.
    [TestCase(true)]
    [TestCase(false)]
    public void DirectAccept_InTheDispatchMap_ChangesNoField(bool portal) {
        GameSession session = Login();
        test.Register(Data() with { Dispatch = new QuestDispatch(QuestDispatchType.DirectAccept, 52010068, 6001, 0) });
        test.EnterMap(TestGameSession.Map(52010068));
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(session.Field, Activator.CreateInstance(portals.FieldType));
        typeof(FieldManager).GetField("<Navigation>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Player, session.Field);
        if (portal) {
            session.Field!.SpawnPortal(new Portal(6001, 0, 0, PortalType.Field, PortalActionType.Touch, new Vector3(50, 60, 0), Vector3.Zero,
                new Vector3(100, 100, 100), 0, 0, false, false, false));
        }
        test.TakeSent();
        Vector3 before = session.Player.Position;

        Accept(session);

        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest) && quest.State == QuestState.Started, Is.True);
            Assert.That(SentOps(), Has.None.EqualTo(SendOp.RequestFieldEnter));
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(session.Field!.MapId, Is.EqualTo(52010068));
            Assert.That(session.Player.Position, Is.EqualTo(portal ? new Vector3(50, 60, 25) : before));
        });
    }

    // A dispatch to its own map with portal 0 names no portal: the field's id-less portal (a hidden marker) does not
    // take the player (riyukuro/MS2Godot#214).
    [Test]
    public void DirectAccept_InTheDispatchMap_PortalZero_DoesNotMoveToAnIdlessPortal() {
        GameSession session = Login();
        test.Register(Data() with { Dispatch = new QuestDispatch(QuestDispatchType.DirectAccept, 52010068, 0, 0) });
        test.EnterMap(TestGameSession.Map(52010068));
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", BindingFlags.Instance | BindingFlags.NonPublic)!;
        portals.SetValue(session.Field, Activator.CreateInstance(portals.FieldType));
        typeof(FieldManager).GetField("<Navigation>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(session.Player, session.Field);
        session.Field!.SpawnPortal(new Portal(0, 0, 0, PortalType.Field, PortalActionType.Interact, new Vector3(50, 60, 0), Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, false, false, true));
        test.TakeSent();
        Vector3 before = session.Player.Position;

        Accept(session);

        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? quest) && quest.State == QuestState.Started, Is.True);
            Assert.That(SentOps(), Has.None.EqualTo(SendOp.UserMoveByPortal));
            Assert.That(session.Player.Position, Is.EqualTo(before));
        });
    }

    // A monologue dispatch moves nothing at the start or the completion itself: only its box's answer does.
    [TestCase(QuestDispatchType.MonologueAccept)]
    [TestCase(QuestDispatchType.MonologueComplete)]
    public void MonologueDispatch_TheStartAndCompletionMoveNothing(QuestDispatchType type) {
        GameSession session = Login();
        test.Register(Dispatching(type, 52000185, 6001));
        Accept(session);
        session.Quest.TryGetQuest(QuestId, out Quest? quest);
        quest!.Conditions[0].Counter = 1;
        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(test.TakeSent().Select(Convert.ToHexString), Does.Not.Contain(MoveError));
        });
    }

    // Quest 8 (the self-starting quests of the field, client/ms2/questmanager_2.cpp:2206): KR 70000001 (daily
    // mission, guideType level) starts; KR 70100000 (daily mission, guideType level_boost) and KR 91000016 (field
    // quest), both autoStart, are ones the client never lists (questdata.cpp:673), so they do not.
    [Test]
    public void StartList_TakesOnlyTheQuestsTheClientLists() {
        GameSession session = Login();
        QuestMetadata Auto(int id, QuestType type, int guideType) {
            QuestMetadata data = TestGameSession.QuestData(id, type);
            return data with { Basic = data.Basic with { AutoStart = true, GuideType = guideType } };
        }
        test.Register(Auto(70000001, QuestType.DailyMission, 1));
        test.Register(Auto(70100000, QuestType.DailyMission, 2));
        test.Register(Auto(91000016, QuestType.FieldQuest, 0));

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(8);
            writer.WriteInt(3);
            writer.WriteInt(70000001);
            writer.WriteInt(70100000);
            writer.WriteInt(91000016);
        }));

        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(70000001, out _), Is.True);
            Assert.That(session.Quest.TryGetQuest(70100000, out _), Is.False);
            Assert.That(session.Quest.TryGetQuest(91000016, out _), Is.False);
            Assert.That(test.Errors, Is.Empty);
        });
    }
    // The quest's item cannot be written: the quest is not started, and the next accept gives the item once. Before,
    // the quest was stored first and its item was lost.
    [TestCase(false)]
    [TestCase(true)]
    public void Accept_TheItemIsNotStored_TheQuestIsNotStarted(bool again) {
        GameSession session = Login();
        QuestMetadata data = Data(acceptItem: true);
        test.Register(data);
        if (again) {
            // A quest completed before and accepted again: its stored row is changed, not made.
            data = Data(acceptItem: true, repeat: 2);
            test.Register(data);
            test.StartQuest(data).State = QuestState.Completed;
        }
        test.FailSave = TestGameSession.NewItem(RewardId);

        Accept(session);
        test.FailSave = null;

        bool held = session.Quest.TryGetQuest(QuestId, out Quest? quest);
        Assert.Multiple(() => {
            Assert.That(held && quest!.State == QuestState.Started, Is.False);
            Assert.That(Held(session), Is.EqualTo(0));
        });
        test.Errors.Clear();

        Accept(session);
        Accept(session);

        Assert.Multiple(() => {
            Assert.That(session.Quest.TryGetQuest(QuestId, out Quest? started) && started.State == QuestState.Started, Is.True);
            Assert.That(Held(session), Is.EqualTo(1));
            Assert.That(session.Item.Inventory.Find(RewardId).Sum(item => test.Row(item.Uid)?.Amount ?? 0), Is.EqualTo(1));
        });
    }

    // The reward item cannot be written: the quest stays open with nothing paid, and the next request pays once.
    // Before, the completion and the mesos were stored first and the item was lost.
    [Test]
    public void Complete_TheItemIsNotStored_TheQuestStaysOpen() {
        GameSession session = Login();
        Quest quest = Started();
        long meso = session.Currency.Meso;
        test.FailSave = TestGameSession.NewItem(RewardId);

        Complete(session);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(Held(session), Is.EqualTo(0));
        });
        test.Errors.Clear();

        Complete(session);
        Complete(session);

        Assert.Multiple(() => {
            Assert.That(quest.State, Is.EqualTo(QuestState.Completed));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso + 100));
            Assert.That(Held(session), Is.EqualTo(2));
            Assert.That(session.Item.Inventory.Find(RewardId).Sum(item => test.Row(item.Uid)?.Amount ?? 0), Is.EqualTo(2));
        });
    }

    // The round's item cannot be written: the round and its points are not given either, and the next claim gives all
    // once. Before, the round was stored first and its item was lost.
    [Test]
    public void FieldMission_TheItemIsNotStored_TheRoundStaysOpen() {
        GameSession session = ConfigLogin();
        test.SetTable(new FieldMissionTable(new Dictionary<int, FieldMissionTable.Entry> {
            [5] = new(5, new ItemComponent(RewardId, 1, 10, ItemTag.None), 2),
        }));
        for (int i = 0; i < 5; i++) {
            test.StartQuest(TestGameSession.QuestData(QuestId + 1 + i, QuestType.FieldMission)).State = QuestState.Completed;
        }
        int points = ExplorationPoints(session.Config);
        void Claim() => handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(26);
            writer.WriteInt(5);
        }));
        test.FailSave = TestGameSession.NewItem(RewardId);

        Claim();
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That((Held(session), session.Config.ExplorationProgress, StoredExploration(session)), Is.EqualTo((0, 0, 0)));
            Assert.That(ExplorationPoints(session.Config), Is.EqualTo(points));
        });
        test.Errors.Clear();

        Claim();
        Claim();

        Assert.Multiple(() => {
            Assert.That((Held(session), session.Config.ExplorationProgress, StoredExploration(session)), Is.EqualTo((10, 5, 5)));
            Assert.That(ExplorationPoints(session.Config), Is.EqualTo(points + 2));
        });
    }
}
