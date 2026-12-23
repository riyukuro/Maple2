using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Mastery 1 (grade reward) and 2 (craft), Fishing 0 in a house, and the end of an improvisation.
public class LifeSkillRefusalTests {
    private const int RewardItemId = 30000001;
    private const int InstrumentItemId = 34000001;

    private TestGameSession test = null!;

    // Mining: grade 1 at 0 without an item, grade 2 at 50 with one item.
    private GameSession StartMastery(int materialId = 0) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(RewardItemId));
        if (materialId != 0) {
            test.Store(TestGameSession.Metadata(materialId, slotMax: 100), amount: 10);
        }
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>> {
            [MasteryType.Mining] = new Dictionary<int, MasteryRewardTable.Entry> {
                [1] = new(0, 0, 0, 0),
                [2] = new(50, RewardItemId, 1, 3),
            },
            // The leisure tab's only grades with a reward in the client's mastery table (Fishing and Music have none).
            [MasteryType.PetTaming] = new Dictionary<int, MasteryRewardTable.Entry> {
                [1] = new(0, 0, 0, 0),
                [2] = new(20000, RewardItemId, 1, 1),
                [3] = new(50000, RewardItemId, 1, 1),
            },
        }));
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry>()));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        test.TakeSent();
        return session;
    }

    private MasteryHandler Handler(GameSession session) {
        return new MasteryHandler {
            ItemMetadata = session.ItemMetadata,
            TableMetadata = test.TableMetadata,
        };
    }

    private void Send(GameSession session, byte command, int id) {
        Handler(session).Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(command);
            writer.WriteInt(id);
        }));
    }

    // Mastery 3: i16 error.
    private static void AssertMasteryError(List<byte[]> sent, MasteryError error) {
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(TestGameSession.Op(sent[0]), Is.EqualTo(SendOp.Mastery));
        Assert.That(sent[0], Has.Length.EqualTo(5));
        Assert.That(sent[0][2], Is.EqualTo(3));
        Assert.That(sent[0][3] | sent[0][4] << 8, Is.EqualTo((int) error));
    }

    private static int MiningId(int grade) => (int) MasteryType.Mining * 1000 + grade;

    [Test]
    public void Reward_OfAGradeIsGivenOnce() {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 50;

        Send(session, 1, MiningId(2));

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Exists(packet => TestGameSession.Op(packet) == SendOp.Mastery && packet[2] == 1), Is.True);
        Assert.That(session.Player.Value.Unlock.MasteryRewardsClaimed.ContainsKey(MiningId(2)), Is.True);

        Send(session, 1, MiningId(2));
        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
    }

    private bool StoredClaim(int id) {
        using GameStorage.Request db = test.Storage.Context();
        Player? stored = db.LoadPlayer(test.AccountId, test.CharacterId, 1, 1);
        return stored!.Unlock.MasteryRewardsClaimed.TryGetValue(id, out bool claimed) && claimed;
    }

    // The claim is stored before its box is given: a crash after the box cannot leave the grade unclaimed in the
    // database. Before, the mark stayed in memory until the next session save.
    [Test]
    public void Reward_TheClaimIsStoredWithTheBox() {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 50;

        Send(session, 1, MiningId(2));

        Assert.That(StoredClaim(MiningId(2)), Is.True);
        Assert.That(Count(session, RewardItemId), Is.EqualTo(3));
        Assert.That(test.Errors, Is.Empty);
    }

    // A save that fails gives nothing and leaves the grade unclaimed.
    [Test]
    public void Reward_AFailedSaveGivesNothing() {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 50;
        test.FailSave = _ => true;

        Send(session, 1, MiningId(2));
        test.FailSave = null;

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
        Assert.That(Count(session, RewardItemId), Is.EqualTo(0));
        Assert.That(session.Player.Value.Unlock.MasteryRewardsClaimed, Is.Empty);
        Assert.That(StoredClaim(MiningId(2)), Is.False);
    }

    // The box cannot be written: the grade stays unclaimed, and the next try gives it. Before, the claim had a store of
    // its own first, so the box was lost.
    [Test]
    public void Reward_ABoxNotStoredLeavesTheClaim() {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 50;
        test.FailSave = TestGameSession.NewItem(RewardItemId);

        Send(session, 1, MiningId(2));
        test.FailSave = null;

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
        Assert.That(Count(session, RewardItemId), Is.EqualTo(0));
        Assert.That(session.Player.Value.Unlock.MasteryRewardsClaimed, Is.Empty);
        Assert.That(StoredClaim(MiningId(2)), Is.False);

        Send(session, 1, MiningId(2));
        Assert.That(Count(session, RewardItemId), Is.EqualTo(3));
        Assert.That(StoredClaim(MiningId(2)), Is.True);
    }

    // The leisure tab's rank 3 (pet taming grade 3, id 11003) is claimed as any grade, after rank 2 or without it.
    [Test]
    public void Reward_LeisureRankThree_IsGiven() {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.PetTaming = 50000;
        int rankTwo = (int) MasteryType.PetTaming * 1000 + 2;
        int rankThree = (int) MasteryType.PetTaming * 1000 + 3;

        Send(session, 1, rankThree);
        Send(session, 1, rankTwo);

        Assert.Multiple(() => {
            Assert.That(StoredClaim(rankThree), Is.True);
            Assert.That(StoredClaim(rankTwo), Is.True);
            Assert.That(Count(session, RewardItemId), Is.EqualTo(2));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    [Test]
    public void Reward_BelowTheGradeValueIsRefused() {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 49;

        Send(session, 1, MiningId(2));

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_invalid_level);
        Assert.That(session.Player.Value.Unlock.MasteryRewardsClaimed, Is.Empty);
    }

    // The id is type * 1000 + grade: 3102 is grade 102 (not in the table), never grade 2 a second time.
    [TestCase(102)]
    [TestCase(1)] // a grade without an item
    [TestCase(3)] // no such grade
    public void Reward_OfAGradeWithoutItemIsRefused(int grade) {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 5000;

        Send(session, 1, MiningId(grade));

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
        Assert.That(session.Player.Value.Unlock.MasteryRewardsClaimed, Is.Empty);
    }

    [TestCase(-1)]
    [TestCase(2)] // a type that does not exist (0) with grade 2
    public void Reward_OfAnIdOutsideTheTableIsRefused(int id) {
        GameSession session = StartMastery();
        session.Player.Value.Character.Mastery.Mining = 5000;

        Send(session, 1, id);

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
    }

    // The mastery window lists gathering, farming, alchemy and cooking only with MasterySecond on and pet taming
    // only with PetBattle on: with the feature off neither a reward nor a craft of that type is given.
    [TestCase(MasteryType.Gathering, "MasterySecond", false, ExpectedResult = false)]
    [TestCase(MasteryType.Farming, "MasterySecond", false, ExpectedResult = false)]
    [TestCase(MasteryType.PetTaming, "PetBattle", false, ExpectedResult = false)]
    [TestCase(MasteryType.Gathering, "MasterySecond", true, ExpectedResult = true)]
    [TestCase(MasteryType.Mining, "MasterySecond", false, ExpectedResult = true)]
    public bool Reward_OfATypeWithoutItsTabIsRefused(MasteryType type, string feature, bool on) {
        GameSession session = StartMastery();
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>> {
            [type] = new Dictionary<int, MasteryRewardTable.Entry> { [2] = new(50, RewardItemId, 1, 3) },
        }));
        Mastery mastery = session.Player.Value.Character.Mastery;
        mastery.Mining = mastery.Foraging = mastery.Farming = mastery.PetTaming = 50;
        if (!on) {
            test.SetFeaturesOff(feature);
        }

        Send(session, 1, (int) type * 1000 + 2);

        return session.Player.Value.Unlock.MasteryRewardsClaimed.ContainsKey((int) type * 1000 + 2);
    }

    [TestCase(MasteryType.Alchemist, "MasterySecond", false, ExpectedResult = 0)]
    [TestCase(MasteryType.Cooking, "MasterySecond", false, ExpectedResult = 0)]
    [TestCase(MasteryType.PetTaming, "PetBattle", false, ExpectedResult = 0)]
    [TestCase(MasteryType.Cooking, "MasterySecond", true, ExpectedResult = 1)]
    [TestCase(MasteryType.Blacksmithing, "MasterySecond", false, ExpectedResult = 1)]
    public int Craft_OfATypeWithoutItsTabIsRefused(MasteryType type, string feature, bool on) {
        GameSession session = StartRecipe(0, 0, type);
        if (!on) {
            test.SetFeaturesOff(feature);
        }

        Send(session, 2, RecipeId);

        return Count(session, RewardItemId);
    }

    private const int RecipeId = 70000001;
    private const int QuestId = 90000710;

    // A smithing tutorial recipe like the KR table's: the quest or a level asked, one item.
    private GameSession StartRecipe(int questId, short requiredLevel, MasteryType type = MasteryType.Blacksmithing, int rewardMastery = 0,
                                    long requiredMeso = 0, int materialId = 0) {
        GameSession session = StartMastery(materialId);
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [RecipeId] = new(RecipeId, type, NoRewardExp: rewardMastery == 0, RequiredMastery: 0, RequiredMeso: requiredMeso,
                RequiredQuests: questId == 0 ? [] : [questId], RequiredLevel: requiredLevel, RewardExp: 0, RewardMastery: rewardMastery,
                HighRateLimitCount: 5, NormalRateLimitCount: 10,
                RequiredItems: materialId == 0 ? [] : [new ItemComponent(materialId, -1, 1, ItemTag.None)], HabitatMapId: [],
                RewardItems: [new ItemComponent(RewardItemId, 1, 1, ItemTag.None)]),
        }));
        // A craft adds manufacturing experience.
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> { [ExpType.manufacturing] = new(1, 1f) }));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, _ => 100L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1_000_000L)));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        return session;
    }

    private static int Count(GameSession session, int itemId) {
        return session.Item.Inventory.Find(itemId).Sum(item => item.Amount);
    }

    // The client crafts only while a required quest is in progress (IsQuestActive): a completed one or none
    // is refused with error 3 and gives nothing.
    [TestCase(QuestState.Completed)]
    [TestCase(QuestState.None)]
    public void Craft_NeedsTheQuestInProgress(QuestState state) {
        GameSession session = StartRecipe(QuestId, 0);
        if (state != QuestState.None) {
            test.SetQuest(QuestId, state);
        }

        Send(session, 2, RecipeId);

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_lack_quest);
        Assert.That(Count(session, RewardItemId), Is.EqualTo(0));
    }

    [Test]
    public void Craft_WithTheQuestInProgressGivesTheItem() {
        GameSession session = StartRecipe(QuestId, 0);
        test.SetQuest(QuestId, QuestState.Started);

        Send(session, 2, RecipeId);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(Count(session, RewardItemId), Is.EqualTo(1));
    }

    // A spend on another thread while the material leaves: the fee was held at the check, so the craft is done and
    // only what was left could go. Before, the fee was taken after the material; that take threw on the short
    // balance, and the material was gone with no craft.
    [Test]
    public void Craft_ASpendWhileTheMaterialLeavesCannotSkipTheFee() {
        const int materialId = 30000002;
        GameSession session = StartRecipe(0, 0, requiredMeso: 1000, materialId: materialId);
        session.Currency.Meso = 1500;
        test.TakeSent();
        long spent = -1;
        test.OnSend = packet => {
            if (spent >= 0 || TestGameSession.Op(packet) != SendOp.ItemInventory) {
                return;
            }
            long left = session.Currency.Meso;
            spent = session.Currency.TryTakeMeso(left, notify: false) ? left : 0;
        };

        Assert.DoesNotThrow(() => Send(session, 2, RecipeId));

        Assert.That(spent, Is.EqualTo(500));
        Assert.That(session.Currency.Meso, Is.Zero);
        Assert.That(Count(session, materialId), Is.EqualTo(9));
        Assert.That(Count(session, RewardItemId), Is.EqualTo(1));
    }

    // The material cannot be taken (locked): the craft is refused and the fee stays.
    [Test]
    public void Craft_WithTheMaterialLockedKeepsTheFee() {
        const int materialId = 30000002;
        GameSession session = StartRecipe(0, 0, requiredMeso: 1000, materialId: materialId);
        session.Currency.Meso = 1500;
        foreach (Item material in session.Item.Inventory.Find(materialId)) {
            material.IsLocked = true;
        }
        test.TakeSent();

        Send(session, 2, RecipeId);

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_lack_item);
        Assert.That(session.Currency.Meso, Is.EqualTo(1500));
    }

    // The craft dialog greys out a recipe above the player's level; the server answers error 7.
    [TestCase((short) 49, 0)]
    [TestCase((short) 50, 1)]
    public void Craft_NeedsTheRecipesLevel(short level, int expected) {
        GameSession session = StartRecipe(0, 50);
        session.Player.Value.Character.Level = level;

        Send(session, 2, RecipeId);

        if (expected == 0) {
            AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_invalid_level);
        }
        Assert.That(Count(session, RewardItemId), Is.EqualTo(expected));
    }

    // A craft gives the mastery the craft dialog shows: 30 raised by the type's ability (100 = 10%), and the
    // mastery update carries it. Another type's ability does nothing.
    [TestCase(MasteryType.Blacksmithing, SpecialAttribute.SmithingRewardMastery, 33)]
    [TestCase(MasteryType.Cooking, SpecialAttribute.CookingRewardMastery, 33)]
    [TestCase(MasteryType.Cooking, SpecialAttribute.SmithingRewardMastery, 30)]
    public void Craft_MasteryIsRaisedByTheTypesAbility(MasteryType type, SpecialAttribute ability, int expected) {
        GameSession session = StartRecipe(0, 0, type, rewardMastery: 30);
        session.Stats.Values[ability].AddTotal(100);

        Send(session, 2, RecipeId);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(session.Mastery[type], Is.EqualTo(expected));
        Assert.That(test.TakeSent().Exists(packet => TestGameSession.Op(packet) == SendOp.Mastery && packet[2] == 0
            && packet[3] == (byte) type && BitConverter.ToInt32(packet, 4) == expected), Is.True);
    }

    // KR 70000055 (smithing, mastery 45810, 5000 meso): 33000075 x13 at 1, 30000447 x50 at 4, a RedCrystal
    // (40100002) x20 at 3 and a BlueCrystal (40100003) x20 at 3, giving 37000037 at 3.
    private const int KrRecipeId = 70000055;
    private const int KrRewardId = 37000037;

    private GameSession StartKrRecipe(params (int Id, ItemTag Tag, int Rarity, int Amount)[] held) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(KrRewardId));
        foreach ((int id, ItemTag tag, int rarity, int amount) in held) {
            ItemMetadata metadata = TestGameSession.Metadata(id, slotMax: 100);
            metadata = metadata with { Property = metadata.Property with { Tag = tag } };
            test.Register(metadata);
            using GameStorage.Request db = test.Storage.Context();
            Assert.That(db.CreateItem(test.CharacterId, new Item(metadata, rarity, amount)), Is.Not.Null);
        }
        test.SetTable(new MasteryRewardTable(new Dictionary<MasteryType, IReadOnlyDictionary<int, MasteryRewardTable.Entry>>()));
        test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
            [KrRecipeId] = new(KrRecipeId, MasteryType.Blacksmithing, NoRewardExp: true, RequiredMastery: 45810, RequiredMeso: 5000,
                RequiredQuests: [], RequiredLevel: 0, RewardExp: 0, RewardMastery: 0, HighRateLimitCount: 0, NormalRateLimitCount: 0,
                RequiredItems: [
                    new ItemComponent(33000075, 1, 13, ItemTag.None),
                    new ItemComponent(30000447, 4, 50, ItemTag.None),
                    new ItemComponent(40100002, 3, 20, ItemTag.RedCrystal),
                    new ItemComponent(40100003, 3, 20, ItemTag.BlueCrystal),
                ], HabitatMapId: [],
                RewardItems: [new ItemComponent(KrRewardId, 3, 1, ItemTag.None)]),
        }));
        test.SetTable(new CommonExpTable(new Dictionary<ExpType, CommonExpTable.Entry> { [ExpType.manufacturing] = new(1, 1f) }));
        test.SetTable(new ExpTable(new Dictionary<int, IReadOnlyDictionary<int, long>> {
            [1] = Enumerable.Range(1, 99).ToDictionary(level => level, _ => 100L),
        }, Enumerable.Range(1, 99).ToDictionary(level => level, _ => 1_000_000L)));
        test.SetServerTable(new PrestigeExpTable(new Dictionary<ExpType, long>()));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        session.Mastery[MasteryType.Blacksmithing] = 45810;
        session.Currency.Meso = 5000;
        test.TakeSent();
        return session;
    }

    // The client counts a tagged material by its tag (GetItemCountByTag(tag, 0)): 40100044 is a RedCrystal too
    // (KR item data), so 20 of it pay the recipe's RedCrystal row. Before, only 40100002 was counted and the craft
    // the client sent was refused.
    [Test]
    public void Craft_KR70000055_ATaggedRowTakesAnyItemOfTheTag() {
        GameSession session = StartKrRecipe((33000075, ItemTag.None, 1, 13), (30000447, ItemTag.None, 4, 50),
            (40100044, ItemTag.RedCrystal, 3, 20), (40100003, ItemTag.BlueCrystal, 3, 20));

        Send(session, 2, KrRecipeId);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(Count(session, KrRewardId), Is.EqualTo(1));
        Assert.That(Count(session, 40100044) + Count(session, 40100003) + Count(session, 30000447) + Count(session, 33000075), Is.Zero);
        Assert.That(session.Currency.Meso, Is.Zero);
    }

    // The client counts a material at any rarity (FUN_140a5f180(id, 0)): 30000447 held at 5 pays the row at 4.
    // Before, the server matched the row's rarity and refused the craft.
    [Test]
    public void Craft_KR70000055_ARowTakesItsItemAtAnyRarity() {
        GameSession session = StartKrRecipe((33000075, ItemTag.None, 1, 13), (30000447, ItemTag.None, 5, 50),
            (40100002, ItemTag.RedCrystal, 3, 20), (40100003, ItemTag.BlueCrystal, 3, 20));

        Send(session, 2, KrRecipeId);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(Count(session, KrRewardId), Is.EqualTo(1));
        Assert.That(Count(session, 30000447), Is.Zero);
    }

    // A short tag (19 RedCrystals) is refused with error 4, and the fee and every material stay.
    [Test]
    public void Craft_KR70000055_AShortTagKeepsEverything() {
        GameSession session = StartKrRecipe((33000075, ItemTag.None, 1, 13), (30000447, ItemTag.None, 4, 50),
            (40100044, ItemTag.RedCrystal, 3, 19), (40100003, ItemTag.BlueCrystal, 3, 20));

        Send(session, 2, KrRecipeId);

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_lack_item);
        Assert.That(session.Currency.Meso, Is.EqualTo(5000));
        Assert.That(Count(session, 40100044), Is.EqualTo(19));
        Assert.That(Count(session, 33000075), Is.EqualTo(13));
        Assert.That(Count(session, KrRewardId), Is.Zero);
    }

    [Test]
    public void Craft_OfAnUnknownRecipeIsRefused() {
        GameSession session = StartMastery();

        Send(session, 2, 12345);

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
    }

    // The craft dialog never sends a craft of a gathering recipe (it has no craft on the gathering tab), and
    // one costs nothing: refused as an unknown recipe, with no item and no mastery. Before, a mining recipe
    // sent as a craft gave its ore and mastery without the object.
    [TestCase(MasteryType.Mining)]
    [TestCase(MasteryType.Gathering)]
    [TestCase(MasteryType.Breeding)]
    [TestCase(MasteryType.Farming)]
    public void Craft_OfAGatheringRecipeIsRefused(MasteryType type) {
        GameSession session = StartRecipe(0, 0, type, rewardMastery: 30);

        Send(session, 2, RecipeId);

        AssertMasteryError(test.TakeSent(), MasteryError.s_mastery_error_unknown);
        Assert.That(Count(session, RewardItemId), Is.EqualTo(0));
        Assert.That(session.Mastery[type], Is.EqualTo(0));
    }

    // With Fishing off the client reads no Fishing packet (fishingmanager.cpp:548): the request is not taken.
    [Test]
    public void Fishing_FeatureOffIsNotTaken() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        session.Fishing = new FishingManager(session, test.TableMetadata, test.ServerTableMetadata);
        test.SetFeaturesOff("Fishing");
        test.TakeSent();

        new FishingHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(1);
        }));

        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(session.GuideObject, Is.Null);
    }

    // Fishing 2: i16 error. The client refuses by itself in a house (error 8).
    [Test]
    public void Fishing_InAHouseIsRefused() {
        test = new TestGameSession();
        GameSession session = test.Start();
        test.EnterHome();
        session.Fishing = new FishingManager(session, test.TableMetadata, test.ServerTableMetadata);
        test.TakeSent();

        new FishingHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(1);
        }));

        List<byte[]> sent = test.TakeSent();
        Assert.That(sent, Has.Count.EqualTo(1));
        Assert.That(TestGameSession.Op(sent[0]), Is.EqualTo(SendOp.Fishing));
        Assert.That(sent[0][2], Is.EqualTo(2));
        Assert.That(sent[0][3] | sent[0][4] << 8, Is.EqualTo((int) FishingError.s_fishing_error_ugcmap));
        Assert.That(session.GuideObject, Is.Null);
    }

    private static int FieldInstruments(GameSession session) {
        FieldInfo field = typeof(FieldManager).GetField("fieldInstruments", BindingFlags.Instance | BindingFlags.NonPublic)!;
        return ((ICollection) field.GetValue(session.Field)!).Count;
    }

    // PlayInstrument 4 ends a score; an improvisation ends with 2, gives nothing and leaves no instrument behind.
    [Test]
    public void Improvisation_EndsWithItsOwnStopAndGivesNothing() {
        test = new TestGameSession();
        ItemMetadata instrument = TestGameSession.Metadata(InstrumentItemId,
            function: new ItemMetadataFunction(ItemFunction.OpenInstrument, "OpenInstrument", "6", false), type: 6);
        test.Register(instrument);
        test.SetTable(new InstrumentTable(new Dictionary<int, InstrumentMetadata> {
            [6] = new(6, 0, 3, 1, 0, 0),
        }));
        Item item = test.Store(instrument);
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        var handler = new InstrumentHandler {
            TableMetadata = test.TableMetadata,
            BanWordStorage = null!,
        };

        handler.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(0);
            writer.WriteLong(item.Uid);
        }));
        Assert.That(session.Instrument, Is.Not.Null);
        Assert.That(session.Instrument!.Improvising, Is.True);
        Assert.That(FieldInstruments(session), Is.EqualTo(1));
        test.TakeSent();

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(4)));
        Assert.That(session.Instrument, Is.Not.Null);
        Assert.That(session.Player.Value.Character.Mastery.Instrument, Is.EqualTo(0));
        Assert.That(test.TakeSentOps(), Has.None.EqualTo(SendOp.ExpUp));

        handler.Handle(session, TestGameSession.Packet(writer => writer.WriteByte(2)));
        Assert.That(session.Instrument, Is.Null);
        Assert.That(FieldInstruments(session), Is.EqualTo(0));
        Assert.That(session.Player.Value.Character.Mastery.Instrument, Is.EqualTo(0));
    }
}
