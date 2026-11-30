using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// Auto mining as KR smartpush 5 has it: requireItem "33000281:AutoMastery,1,1", one item of the AutoMastery tag per
// gather. The client asks for min(items held, gathers left) (CSmartPushAutoInteraction::vfunc_3, smartpush.cpp); the
// recipe's count today stops the gathers at the recipe's max count, and a gather that is not made takes no item.
public class SmartPushAutoInteractionTests {
    private const int PushId = 5;
    private const int RecipeId = 30000001; // KR limits: high 8, normal 10, max count 13
    private const int TicketId = 33000281;
    private const int RewardItemId = 20099901;

    private TestGameSession test = null!;
    private GameSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new SmartPushTable(new Dictionary<int, SmartPushMetadata> {
            [PushId] = new(PushId, "AutoMining", SmartPushType.autoInteraction, 3, 0, new IngredientInfo(ItemTag.AutoMastery, 1), TicketId),
        }));
        var recipe = new MasteryRecipeTable.Entry(RecipeId, MasteryType.Mining, NoRewardExp: true, RequiredMastery: 0, RequiredMeso: 0,
            RequiredQuests: [], RequiredLevel: 0, RewardExp: 0, RewardMastery: 0, HighRateLimitCount: 8, NormalRateLimitCount: 10,
            RequiredItems: [], HabitatMapId: [], RewardItems: [new ItemComponent(RewardItemId, 1, 1, ItemTag.None)]);
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> { [RecipeId] = recipe }));
        test.Register(TestGameSession.Metadata(RewardItemId));
        ItemMetadata ticket = TestGameSession.Metadata(TicketId, type: 4);
        test.Store(ticket with { Property = ticket.Property with { Tag = ItemTag.AutoMastery } }, amount: 3);
        session = test.Start();
        test.SetGatheringCounts();
        test.EnterMap(TestGameSession.Map(2000001));
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() => session.Dispose();

    private int Tickets() => session.Item.Inventory.Filter(item => item.Metadata.Property.Tag == ItemTag.AutoMastery).Sum(item => item.Amount);

    private void Push(int count) {
        new SmartPushHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(PushId);
            writer.WriteInt(count);
            writer.WriteInt(RecipeId);
            writer.WriteBool(false);
        }));
    }

    [Test]
    public void OneItemPerGather() {
        Push(2);
        Assert.That(Tickets(), Is.EqualTo(1));
        Assert.That(session.Config.GatheringCounts[RecipeId], Is.EqualTo(2));
    }

    // 12 gathers made today: one is left (the 13th gives a rate of 0). A count of 3 makes one gather and takes one item.
    [Test]
    public void NoItemTakenPastTheMaxCount() {
        session.Config.GatheringCounts[RecipeId] = 12;
        Push(3);
        Assert.That(session.Config.GatheringCounts[RecipeId], Is.EqualTo(13));
        Assert.That(Tickets(), Is.EqualTo(2));
    }
}
