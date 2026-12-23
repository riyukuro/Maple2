using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using GameItem = Maple2.Model.Game.Item;

namespace Maple2.Server.Tests.Game.Manager;

// A completed quest takes the items its item_exist conditions ask for, each by its amount: the stacks' ItemInventory
// packets (1 removed, 2 the new amount) come right before the quest's complete packet, as KMS2 sends them.
public class QuestTakesItemsTests {
    private const int QuestId = 90000001;
    private const int ItemA = 30000082;
    private const int ItemB = 30000102;
    private const int RewardId = 20000001;

    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(RewardId, slotMax: 999));
    }

    private GameSession Start(short? bagSlots = null) {
        if (bagSlots != null) {
            test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabMiscCount = [bagSlots.Value, 0] });
        }
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        test.SetTable(new FameTable([], new Dictionary<int, AllianceType>()));
        test.SetTable(new ChangeJobTable(new Dictionary<Job, ChangeJobMetadata>()));
        test.SetTable(new ChapterBookTable(new Dictionary<int, ChapterBookTable.Entry>()));
        test.SetTable(new QuestMaskNpcTable(new Dictionary<int, IReadOnlyDictionary<int, QuestMaskNpcTable.Mask>>()));
        return test.Start();
    }

    private static ConditionMetadata Wants(int itemId, int amount, ConditionType type = ConditionType.item_exist) =>
        new(type, amount, new ConditionMetadata.Parameters(Integers: [itemId]), null);

    // A started quest with its counts taken from the bag; its reward is one item.
    private Quest Quest(int id, int rewardId, params ConditionMetadata[] conditions) {
        QuestMetadata data = TestGameSession.QuestData(id);
        return Begin(data with {
            Basic = data.Basic with { CompleteNpc = 11000001 },
            RemoteComplete = new QuestRemoteComplete(QuestRemoteType.Popup, 0, false),
            CompleteReward = data.CompleteReward with { EssentialItem = [new QuestMetadataReward.Item(rewardId, 1, 1)] },
            Conditions = conditions,
        });
    }

    private Quest Begin(QuestMetadata data) {
        Quest quest = test.StartQuest(data);
        foreach (int itemId in data.Conditions.Select(QuestRules.HeldItem).Where(itemId => itemId != 0).Distinct()) {
            test.Session.Quest.UpdateHeld(itemId);
        }
        test.TakeSent();
        return quest;
    }

    private int Held(int itemId) => test.Session.Item.Inventory.Find(itemId).Sum(item => item.Amount);

    private long Stored(int itemId) {
        using var context = new Ms2Context(test.Options);
        return context.Item.Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => (long) row.Amount);
    }

    private static string Hex(Maple2.PacketLib.Tools.ByteWriter packet) => Convert.ToHexString(packet.ToArray());
    private List<string> Sent() => test.TakeSent().Select(Convert.ToHexString).ToList();
    private static string Missing => Hex(QuestPacket.Error(QuestError.s_quest_error_consume_fail));

    // Recorded KMS2 completions: the quest, its item, the stack held, the amount the condition asks for, what stayed.
    [TestCase(10002810, 30000492, 10, 10, 0)]
    [TestCase(50001572, 20000016, 6, 5, 1)]
    [TestCase(90000432, 30000553, 5, 4, 1)]
    [TestCase(90000600, 33000023, 6, 5, 1)]
    [TestCase(90000730, 33000166, 8, 5, 3)]
    public void Complete_TakesTheConditionsAmountBeforeTheQuest(int questId, int itemId, int held, int wanted, int left) {
        long uid = test.Store(TestGameSession.Metadata(itemId, slotMax: 999), held).Uid;
        GameSession session = Start();
        Quest quest = Quest(questId, RewardId, Wants(itemId, wanted));

        Assert.That(session.Quest.Complete(quest), Is.True);

        List<string> sent = Sent();
        int complete = sent.IndexOf(Hex(QuestPacket.Complete(quest)));
        Assert.Multiple(() => {
            Assert.That(complete, Is.GreaterThan(0));
            Assert.That(sent.ElementAtOrDefault(complete - 1), Is.EqualTo(Hex(left == 0 ? ItemInventoryPacket.Remove(uid) : ItemInventoryPacket.UpdateAmount(uid, left))));
            Assert.That(Held(itemId), Is.EqualTo(left));
            // Stored with the completion, before any session save.
            Assert.That(Stored(itemId), Is.EqualTo(left));
            Assert.That(Held(RewardId), Is.EqualTo(1));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Recorded for 50001652: both items, in the order of the conditions.
    [Test]
    public void Complete_TakesEachConditionsItem() {
        long b = test.Store(TestGameSession.Metadata(ItemB)).Uid;
        long a = test.Store(TestGameSession.Metadata(ItemA)).Uid;
        GameSession session = Start();
        Quest quest = Quest(50001652, RewardId, Wants(ItemA, 1), Wants(ItemB, 1));

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That(Sent().Take(3), Is.EqualTo(new[] { Hex(ItemInventoryPacket.Remove(a)), Hex(ItemInventoryPacket.Remove(b)), Hex(QuestPacket.Complete(quest)) }));
    }

    [Test]
    public void Complete_TakesOverSeveralStacks() {
        foreach (int amount in new[] { 5, 5, 2 }) {
            test.Store(TestGameSession.Metadata(ItemA, slotMax: 5), amount);
        }
        GameSession session = Start();
        Quest quest = Quest(QuestId, RewardId, Wants(ItemA, 8));

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That((Held(ItemA), Stored(ItemA)), Is.EqualTo((4, 4L)));
    }

    // The client counts a locked stack too, so the quest shows done; the completion is refused with its text, nothing
    // is taken or given, and unlocked the quest completes.
    [Test]
    public void Complete_LockedItemsAreRefusedAndTheQuestStays() {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 5), 5);
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 5), 3);
        GameSession session = Start();
        Quest quest = Quest(QuestId, RewardId, Wants(ItemA, 8));
        GameItem locked = session.Item.Inventory.Find(ItemA).First();
        locked.IsLocked = true;

        Assert.Multiple(() => {
            Assert.That(session.Quest.Complete(quest), Is.False);
            Assert.That(Sent(), Is.EqualTo(new[] { Missing }));
            Assert.That(quest.State, Is.EqualTo(QuestState.Started));
            Assert.That((Held(ItemA), Stored(ItemA), Held(RewardId)), Is.EqualTo((8, 8L, 0)));
        });

        locked.IsLocked = false;
        Assert.That(session.Quest.Complete(quest), Is.True);
        Assert.That((Held(ItemA), Held(RewardId)), Is.EqualTo((0, 1)));
    }

    // Items gone since the count was met: the count falls with them, the client's request gets the client's text, and
    // the quest completes once they are held again.
    [Test]
    public void Complete_ItemsGoneIsRefusedUntilTheyAreHeldAgain() {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), 5);
        GameSession session = Start();
        Quest quest = Quest(QuestId, RewardId, Wants(ItemA, 5));
        Assert.That(session.Item.Inventory.Remove(session.Item.Inventory.Find(ItemA).Single().Uid, out _, 2), Is.True);
        Assert.That(quest.Conditions[0].Counter, Is.EqualTo(3));
        test.TakeSent();

        Request(session, quest.Id);
        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Missing }));
            Assert.That((quest.State, Held(ItemA), Held(RewardId)), Is.EqualTo((QuestState.Started, 3, 0)));
        });

        Assert.That(session.Item.Inventory.Add(test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), 2)), Is.True);
        Request(session, quest.Id);
        Assert.That((quest.State, Held(ItemA), Held(RewardId)), Is.EqualTo((QuestState.Completed, 0, 1)));
    }

    private void Request(GameSession session, int questId) {
        var handler = new QuestHandler { TableMetadata = test.TableMetadata, ServerTableMetadata = test.ServerTableMetadata };
        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteInt(questId);
            writer.WriteInt(0);
            writer.WriteInt(0);
        }));
    }

    // Two clicks: the second finds the quest completed and takes nothing.
    [Test]
    public void Complete_TwiceTakesOnce() {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), 12);
        GameSession session = Start();
        Quest quest = Quest(QuestId, RewardId, Wants(ItemA, 5));

        Request(session, quest.Id);
        Request(session, quest.Id);

        Assert.That((Held(ItemA), Stored(ItemA), Held(RewardId)), Is.EqualTo((7, 7L, 1)));
    }

    // Two quests that ask for the same item: the first takes it, the other's count falls and it is refused.
    [Test]
    public void Complete_LowersTheCountOfAnotherQuest() {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), 7);
        GameSession session = Start();
        Quest first = Quest(QuestId, RewardId, Wants(ItemA, 5));
        Quest second = Quest(QuestId + 1, RewardId, Wants(ItemA, 5));

        Request(session, first.Id);
        Assert.Multiple(() => {
            Assert.That(second.Conditions[0].Counter, Is.EqualTo(2));
            Assert.That(Sent(), Does.Contain(Hex(QuestPacket.Update(second))));
        });
        Request(session, second.Id);

        Assert.Multiple(() => {
            Assert.That(Sent(), Is.EqualTo(new[] { Missing }));
            Assert.That((second.State, Held(ItemA), Held(RewardId)), Is.EqualTo((QuestState.Started, 2, 1)));
        });
    }

    // One bag slot: the stack taken whole leaves its slot to the reward; one taken in part does not, and nothing is taken.
    [TestCase(5, true)]
    [TestCase(6, false)]
    public void Complete_TheFreedSlotTakesTheReward(int held, bool completed) {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), held);
        GameSession session = Start(bagSlots: 1);
        Quest quest = Quest(QuestId, RewardId, Wants(ItemA, 5));

        Assert.Multiple(() => {
            Assert.That(session.Quest.Complete(quest), Is.EqualTo(completed));
            Assert.That((Held(ItemA), Held(RewardId)), Is.EqualTo(completed ? (0, 1) : (held, 0)));
            Assert.That(quest.State, Is.EqualTo(completed ? QuestState.Completed : QuestState.Started));
            Assert.That(test.Mailed(RewardId), Is.EqualTo(0));
            Assert.That(Sent().Contains(Hex(ItemInventoryPacket.Error(ItemInventoryError.s_err_inventory))), Is.EqualTo(!completed));
        });
    }

    // The reward is the item taken (NA 10001562 asks for 30000088 and gives one back).
    [TestCase(1, 1)]
    [TestCase(3, 3)]
    public void Complete_TheRewardMayBeTheSameItem(int held, int after) {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), held);
        GameSession session = Start(bagSlots: 1);
        Quest quest = Quest(QuestId, ItemA, Wants(ItemA, 1));

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That((Held(ItemA), Stored(ItemA)), Is.EqualTo((after, (long) after)));
    }

    // The GM command and the trigger completion skip the conditions: what is held of the items is taken.
    [TestCase(0, 0)]
    [TestCase(3, 0)]
    [TestCase(9, 4)]
    public void Complete_WithoutConditionsTakesWhatIsHeld(int held, int left) {
        if (held > 0) {
            test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), held);
        }
        GameSession session = Start();
        Quest quest = Quest(QuestId, RewardId, Wants(ItemA, 5));

        Assert.That(session.Quest.Complete(quest, bypassConditions: true), Is.True);

        Assert.That((Held(ItemA), Held(RewardId)), Is.EqualTo((left, 1)));
    }

    // Complete all: each quest takes its own items; the one whose items the other took stays open.
    [Test]
    public void CompleteAllianceQuests_TakesEachQuestsItems() {
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), 7);
        test.Store(TestGameSession.Metadata(ItemB, slotMax: 999), 4);
        GameSession session = Start();
        Quest[] quests = new[] { Wants(ItemA, 5), Wants(ItemA, 5), Wants(ItemB, 3) }.Select((condition, i) => {
            QuestMetadata data = TestGameSession.QuestData(91000001 + i, QuestType.AllianceQuest);
            return Begin(data with { Basic = data.Basic with { Alliance = AllianceType.MapleAlliance, Repeat = 2 }, Conditions = [condition] });
        }).ToArray();

        Assert.That(session.Quest.CompleteAllianceQuests(AllianceType.MapleAlliance), Is.EqualTo(2));

        Assert.Multiple(() => {
            Assert.That(quests.Select(quest => quest.State), Is.EqualTo(new[] { QuestState.Completed, QuestState.Started, QuestState.Completed }));
            Assert.That((Held(ItemA), Held(ItemB)), Is.EqualTo((2, 1)));
        });
    }

    // Completion tickets pay in place of the conditions: the quest's items stay.
    [Test]
    public void CompleteWithTickets_KeepsTheItems() {
        const int ticketId = 20300001;
        ItemMetadata ticket = TestGameSession.Metadata(ticketId, slotMax: 999);
        test.Store(ticket with { Property = ticket.Property with { Tag = ItemTag.FameCompletionTicket } }, 15);
        test.Store(TestGameSession.Metadata(ItemA, slotMax: 999), 5);
        GameSession session = Start();
        QuestMetadata data = TestGameSession.QuestData(91000001, QuestType.AllianceQuest);
        Quest quest = Begin(data with {
            Basic = data.Basic with { Alliance = AllianceType.MapleAlliance, Rank = 4, CompletionTicket = true },
            Conditions = [Wants(ItemA, 5)],
        });

        Assert.That(session.Quest.CompleteWithTickets(quest.Id), Is.True);

        Assert.That((Held(ticketId), Held(ItemA)), Is.EqualTo((5, 5)));
    }

    // KR 90000794 asks to have a pet with item_inven: nothing is taken.
    [Test]
    public void Complete_ItemInvenTakesNothing() {
        test.Store(TestGameSession.Metadata(ItemA));
        GameSession session = Start();
        Quest quest = Quest(90000794, RewardId, Wants(ItemA, 1, ConditionType.item_inven));

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That((Held(ItemA), Held(RewardId)), Is.EqualTo((1, 1)));
    }

    // NA 90000794 asks for the pet 61000002 with item_exist: the player's pet, which may be a raised one, stays.
    [Test]
    public void Complete_APetIsNotTaken() {
        const int petId = 61000002;
        test.Store(TestGameSession.Metadata(petId, slotMax: 1));
        GameSession session = Start();
        Quest quest = Quest(90000794, RewardId, Wants(petId, 1));

        Assert.That(session.Quest.Complete(quest), Is.True);

        Assert.That((Held(petId), Stored(petId), Held(RewardId)), Is.EqualTo((1, 1L, 1)));
    }

    // Of several stacks the one worth least goes first, whatever its place in the bag: the lower rarity, then the bound
    // one, then the one that expires first.
    [Test]
    public void PlanQuestItems_TakesTheStackWorthLeastFirst() {
        foreach (int rarity in new[] { 4, 1, 1, 1, 1 }) {
            test.Store(TestGameSession.Metadata(ItemA, slotMax: 5), 5, rarity: rarity);
        }
        GameSession session = Start();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        GameItem rare = session.Item.Inventory.Find(ItemA).Single(item => item.Rarity == 4);
        GameItem[] stacks = session.Item.Inventory.Find(ItemA).Where(item => item.Rarity == 1).ToArray();
        Assume.That(stacks, Has.Length.EqualTo(4));
        stacks[1].ExpiryTime = now + 7200;
        stacks[2].ExpiryTime = now + 3600;
        stacks[3].Transfer = new ItemTransfer(binding: new ItemBinding(test.CharacterId, "Bound"));

        Assert.That(session.Item.Inventory.PlanQuestItems([(ItemA, 23)], partial: false), Is.EqualTo(new[] {
            (stacks[3].Uid, 5), (stacks[2].Uid, 5), (stacks[1].Uid, 5), (stacks[0].Uid, 5), (rare.Uid, 3),
        }));
        Assert.That(session.Item.Inventory.PlanQuestItems([(ItemA, 26)], partial: false), Is.Null);
    }

    [Test]
    public void ItemsTaken_OfItemExistOnlyEachItemOnce() {
        ConditionMetadata[] conditions = [
            Wants(ItemB, 2), Wants(ItemA, 1, ConditionType.item_inven), Wants(ItemA, 3), Wants(ItemB, 4),
            new(ConditionType.item_add, 1, new ConditionMetadata.Parameters(Integers: [RewardId]), null), new(ConditionType.item_exist, 1, null, null),
        ];
        Assert.That(QuestRules.ItemsTaken(conditions), Is.EqualTo(new[] { (ItemB, 4), (ItemA, 3) }));
    }
}
