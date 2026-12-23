using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game;

// Auto mining as KR smartpush 5 has it: requireItem "33000281:AutoMastery,1,1", one item of the AutoMastery tag per
// gather. The client asks for min(items held, gathers left) (CSmartPushAutoInteraction::vfunc_3, smartpush.cpp); the
// recipe's count today stops the gathers at the recipe's max count, and a gather that is not made takes no item.
// The client offers it for an object (mining, gathering) or a cube (breeding, farming) of the push's life skill in reach,
// with the recipe's level and quest, and a cube only in a home of the character's own account; a request without one of
// these is refused whole, before an item is taken.
public class SmartPushAutoInteractionTests {
    private const int PushId = 5;
    private const int RecipeId = 30000001; // KR limits: high 8, normal 10, max count 13
    private const int TicketId = 33000281;
    private const int RewardItemId = 20099901;
    private const int FarmingPushId = 8;
    private const int FarmingRecipeId = 30000101;
    private const int LevelRecipeId = 30000002; // asks for 500 mining mastery
    private const int QuestRecipeId = 30000003; // asks for quest 90000001 in progress
    private const int QuestId = 90000001;
    private const int Reach = 150; // MasteryObjectInteractionDistance; each reach test adds ReachSlack (150)

    private TestGameSession test = null!;
    private GameSession session = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.SetTable(new SmartPushTable(new Dictionary<int, SmartPushMetadata> {
            [PushId] = new(PushId, "AutoMining", SmartPushType.autoInteraction, 3, 0, new IngredientInfo(ItemTag.AutoMastery, 1), TicketId),
            [FarmingPushId] = new(FarmingPushId, "AutoFarming", SmartPushType.autoInteraction, 6, 0, new IngredientInfo(ItemTag.AutoMastery, 1), TicketId),
        }));
        var recipe = new MasteryRecipeTable.Entry(RecipeId, MasteryType.Mining, NoRewardExp: true, RequiredMastery: 0, RequiredMeso: 0,
            RequiredQuests: [], RequiredLevel: 0, RewardExp: 0, RewardMastery: 0, HighRateLimitCount: 8, NormalRateLimitCount: 10,
            RequiredItems: [], HabitatMapId: [], RewardItems: [new ItemComponent(RewardItemId, 1, 1, ItemTag.None)]);
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [RecipeId] = recipe,
            [LevelRecipeId] = recipe with { Id = LevelRecipeId, RequiredMastery = 500 },
            [QuestRecipeId] = recipe with { Id = QuestRecipeId, RequiredQuests = [QuestId] },
            [FarmingRecipeId] = recipe with { Id = FarmingRecipeId, Type = MasteryType.Farming },
        }));
        test.Register(TestGameSession.Metadata(RewardItemId));
        ItemMetadata ticket = TestGameSession.Metadata(TicketId, type: 4);
        test.Store(ticket with { Property = ticket.Property with { Tag = ItemTag.AutoMastery } }, amount: 3);
        session = test.Start();
        test.SetServerTable(new ConstantsTable(MasteryObjectInteractionDistance: Reach));
        test.SetGatheringCounts();
        test.EnterMap(TestGameSession.Map(2000001));
        AddObject(RecipeId);
        test.TakeSent();
    }

    [TearDown]
    public void TearDown() => session.Dispose();

    private int Tickets() => session.Item.Inventory.Filter(item => item.Metadata.Property.Tag == ItemTag.AutoMastery).Sum(item => item.Amount);

    private int Gathers(int recipeId) => session.Config.GatheringCounts.TryGetValue(recipeId, out int count) ? count : 0;

    // An object of the recipe, this far from the player.
    private void AddObject(int recipeId, float distance = 0) {
        var row = new InteractObjectMetadata(recipeId, InteractType.Gathering, Collection: 0, ReactCount: 0, TargetPortalId: 0, GuildPosterId: 0,
            WeaponItemId: 0, new InteractObjectMetadataItem(0, 0, 0, 0, recipeId), new InteractObjectMetadataTime(1000, 767, 0),
            new InteractObjectMetadataDrop(0, [], [], 0, 0), new InteractObjectMetadataEffect([], [], 0, 0), [], InteractionDistance: 155);
        FieldInteract interact = test.AddInteract(row, new InteractGatheringObject($"object-{recipeId}", new Ms2InteractActor(recipeId, Vector3.Zero, Vector3.Zero)));
        interact.Position = session.Player.Position + new Vector3(distance, 0, 0);
    }

    private void AddFarm(float distance) {
        FieldFunctionInteract farm = test.AddFunctionCube(new InteractCube(new Vector3B((sbyte) 1, (sbyte) 0, (sbyte) 0), new FunctionCubeMetadata(50400001, FarmingRecipeId,
            ConfigurableCubeType.None, InteractCubeState.Available, InteractCubeControlType.Farming, [], 0, null)));
        farm.Position = session.Player.Position + new Vector3(distance, 0, 0);
    }

    private void AssertGathered(int recipeId, int gathers) {
        Assert.Multiple(() => {
            Assert.That(Tickets(), Is.EqualTo(3 - gathers));
            Assert.That(Gathers(recipeId), Is.EqualTo(gathers));
            Assert.That(test.TakeSentOps().Contains(SendOp.SmartPush), Is.EqualTo(gathers > 0));
        });
    }

    private void AssertRefused(int recipeId, MasteryError error) {
        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(Tickets(), Is.EqualTo(3));
            Assert.That(Gathers(recipeId), Is.Zero);
            Assert.That(sent, Is.EqualTo(error == 0 ? [] : new[] { MasteryPacket.Error(error).ToArray() }));
        });
    }

    private void Push(int count, int recipeId = RecipeId, int pushId = PushId) {
        new SmartPushHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(pushId);
            writer.WriteInt(count);
            writer.WriteInt(recipeId);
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

    [Test]
    public void Level_TooLowIsRefused() {
        AddObject(LevelRecipeId);
        session.Player.Value.Character.Mastery.Mining = 499;
        Push(2, LevelRecipeId);
        AssertRefused(LevelRecipeId, MasteryError.s_mastery_error_lack_mastery);
    }

    [Test]
    public void Level_ReachedGathers() {
        AddObject(LevelRecipeId);
        session.Player.Value.Character.Mastery.Mining = 500;
        Push(2, LevelRecipeId);
        AssertGathered(LevelRecipeId, 2);
    }

    [Test]
    public void Quest_NotTakenIsRefused() {
        AddObject(QuestRecipeId);
        Push(2, QuestRecipeId);
        AssertRefused(QuestRecipeId, MasteryError.s_mastery_error_lack_quest);
    }

    [Test]
    public void Quest_InProgressGathers() {
        AddObject(QuestRecipeId);
        test.SetQuest(QuestId, QuestState.Started);
        test.TakeSent();
        Push(2, QuestRecipeId);
        AssertGathered(QuestRecipeId, 2);
    }

    // The mining push with a farming recipe whose cube is right here, and the farming push with a mining recipe.
    [TestCase(PushId, FarmingRecipeId)]
    [TestCase(FarmingPushId, RecipeId)]
    public void RecipeOfAnotherLifeSkill_IsRefused(int pushId, int recipeId) {
        test.EnterHome();
        AddObject(RecipeId);
        AddFarm(distance: 0);
        test.TakeSent();
        Push(2, recipeId, pushId);
        AssertRefused(recipeId, 0);
    }

    // The row's interactionDistance (155) and the slack (150).
    [TestCase(155, true)]
    [TestCase(300, true)]
    [TestCase(310, false)]
    [TestCase(5000, false)]
    public void Object_MustBeInReach(float distance, bool gathers) {
        session.Field!.TryGetInteract($"object-{RecipeId}", out FieldInteract? interact);
        interact!.Position = session.Player.Position + new Vector3(distance, 0, 0);
        Push(2);
        if (gathers) {
            AssertGathered(RecipeId, 2);
        } else {
            AssertRefused(RecipeId, 0);
        }
    }

    // A cube within FunctionCubeDistance (125) is always in reach.
    [TestCase(125, true)]
    [TestCase(295, true)]
    [TestCase(310, false)]
    public void Cube_MustBeInReach(float distance, bool gathers) {
        test.EnterHome();
        AddFarm(distance);
        test.TakeSent();
        Push(2, FarmingRecipeId, FarmingPushId);
        if (gathers) {
            AssertGathered(FarmingRecipeId, 2);
        } else {
            AssertRefused(FarmingRecipeId, 0);
        }
    }

    // The farm of another account's home, right where the visitor stands: the client offers nothing there.
    [Test]
    public void CubeInAnotherHome_IsRefused() {
        test.EnterHome(owner: test.AccountId + 1);
        AddFarm(distance: 0);
        test.TakeSent();
        Push(2, FarmingRecipeId, FarmingPushId);
        AssertRefused(FarmingRecipeId, 0);
    }

    // Only an object of the recipe itself counts: the field has one of another mining recipe.
    [Test]
    public void ObjectOfAnotherRecipe_IsRefused() {
        session.Player.Value.Character.Mastery.Mining = 500;
        Push(2, LevelRecipeId);
        AssertRefused(LevelRecipeId, 0);
    }
}
