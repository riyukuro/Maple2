using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// What is used up for something that is stored at once is stored as used up before it, or with it: the items of an
// automatic gather, the price of an automatic push, the donated items, the tickets and games behind a game's reward.
public class StoredUseMySqlTests : MySqlSessionTests {
    private const int Ticket = 33000281, Gift = 20000032, RecipeId = 30000001, EventId = 7301;

    private Item ticket = null!;

    private void Begin(Action? setup = null) {
        Login();
        ItemMetadata metadata = TestGameSession.Metadata(Ticket, type: 4);
        ticket = test.Store(metadata with { Property = metadata.Property with { Tag = ItemTag.AutoMastery } }, amount: 3);
        test.Register(TestGameSession.Metadata(Gift));
        setup?.Invoke();
        Start();
    }

    private (int Bag, int Stored) Tickets() => (BagCount(Ticket), StoredCount(Ticket));

    // Stops the next store: at the item's row or at the commit.
    private void Refuse(string at) {
        if (at == "row") {
            test.FailSave = context => context.ChangeTracker.Entries<Maple2.Database.Model.Item>().Any();
        } else {
            FailCommit(stored: false);
        }
    }

    [Test]
    public void AutoGather_TheItemsAreStoredAsTaken_BeforeTheFirstGather([Values("stored", "row", "commit")] string at) {
        Begin(() => {
            test.SetTable(new SmartPushTable(new Dictionary<int, SmartPushMetadata> {
                [5] = new(5, "AutoMining", SmartPushType.autoInteraction, 3, 0, new IngredientInfo(ItemTag.AutoMastery, 1), Ticket),
            }));
            test.SetTable(new MasteryRecipeTable(new Dictionary<int, MasteryRecipeTable.Entry> {
                [RecipeId] = new(RecipeId, MasteryType.Mining, NoRewardExp: true, RequiredMastery: 0, RequiredMeso: 0,
                    RequiredQuests: [], RequiredLevel: 0, RewardExp: 0, RewardMastery: 0, HighRateLimitCount: 8, NormalRateLimitCount: 10,
                    RequiredItems: [], HabitatMapId: [], RewardItems: [new ItemComponent(Gift, 1, 1, ItemTag.None)]),
            }));
        });
        test.SetServerTable(new ConstantsTable(MasteryObjectInteractionDistance: 150));
        test.SetGatheringCounts();
        test.EnterMap(TestGameSession.Map(2000001));
        var row = new InteractObjectMetadata(RecipeId, InteractType.Gathering, Collection: 0, ReactCount: 0, TargetPortalId: 0, GuildPosterId: 0,
            WeaponItemId: 0, new InteractObjectMetadataItem(0, 0, 0, 0, RecipeId), new InteractObjectMetadataTime(1000, 767, 0),
            new InteractObjectMetadataDrop(0, [], [], 0, 0), new InteractObjectMetadataEffect([], [], 0, 0), [], InteractionDistance: 155);
        FieldInteract interact = test.AddInteract(row, new InteractGatheringObject("object", new Ms2InteractActor(RecipeId, Vector3.Zero, Vector3.Zero)));
        interact.Position = session.Player.Position;
        if (at != "stored") {
            Refuse(at);
        }

        new SmartPushHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteInt(5);
            writer.WriteInt(2);
            writer.WriteInt(RecipeId);
            writer.WriteBool(false);
        }));

        int gathers = at == "stored" ? 2 : 0;
        Assert.That(Tickets(), Is.EqualTo((3 - gathers, 3 - gathers)));
        Assert.That((session.Config.GatheringCounts.TryGetValue(RecipeId, out int gathered) ? gathered : 0), Is.EqualTo(gathers));
    }

    [Test]
    public void Donation_TheItemsAreStoredAsTaken_AllOrNone([Values("stored", "row", "commit")] string at) {
        const int Gear = 11400001;
        var gear = new List<Item>();
        Begin(() => {
            for (int i = 0; i < 2; i++) {
                Item piece = test.Store(TestGameSession.Metadata(Gear, EquipSlot.CL, type: 1));
                piece.Rarity = 4;
                gear.Add(piece);
            }
            test.SetTable(new ItemBreakTable(new Dictionary<int, IReadOnlyList<ItemBreakTable.Ingredient>>()));
            test.SetTable(new GachaInfoTable(new Dictionary<int, GachaInfoTable.Entry>()));
        });
        session.DismantleOpened = true;
        session.DismantleType = 2; // the donation box
        for (int i = 0; i < 2; i++) {
            session.DismantleStaging[i] = (gear[i].Uid, 1);
        }
        if (at != "stored") {
            Refuse(at);
        }

        new ItemDismantleHandler { ItemMetadata = session.ItemMetadata, TableMetadata = test.TableMetadata }
            .Handle(session, TestGameSession.Packet(writer => writer.WriteByte(3)));

        int left = at == "stored" ? 0 : 2;
        Assert.That((BagCount(Gear), StoredCount(Gear)), Is.EqualTo((left, left)));
        Assert.That(session.DismantleStaging.Count(slot => slot.Uid != 0), Is.EqualTo(left), "refused, the slots stay as they were");
    }

    // A reward of the day's games: the games that open it and the tickets they took are stored in its save.
    [Test]
    public void GameReward_IsStoredWithItsGamesAndTickets([Values("stored", "row", "commit")] string at) {
        Begin(() => test.AddEvent(EventId, GameEventType.RPS, new Rps(Ticket, [new Rps.RewardData(1, [new RewardItem(Gift, 1, 2)])], string.Empty)));
        long expires = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        session.GameEvent.Get(GameEventUserValueType.RPSDailyMatches, EventId, expires);
        session.GameEvent.Set(EventId, GameEventUserValueType.RPSDailyMatches, 1);
        Assume.That(session.Item.Inventory.Consume(ticket.Uid, 1), Is.True);
        Assume.That(Tickets(), Is.EqualTo((2, 3)), "a game alone waits for the session save");
        if (at != "stored") {
            Refuse(at);
        }

        new MicrogameHandler().Handle(session, TestGameSession.Packet(writer => {
            writer.WriteShort(RpsRules.ClaimReward);
            writer.WriteInt(0);
        }));

        bool stored = at == "stored";
        Assert.That((BagCount(Gift), StoredCount(Gift)), Is.EqualTo(stored ? (2, 2) : (0, 0)));
        Assert.That((Tickets(), Value(GameEventUserValueType.RPSDailyMatches)), Is.EqualTo(stored ? ((2, 2), "1") : ((2, 3), null)));
    }

    private string? Value(GameEventUserValueType type) {
        using var context = new Ms2Context(test.Options);
        return context.GameEventUserValue.Where(value => value.CharacterId == test.CharacterId && value.Type == type)
            .Select(value => value.Value).FirstOrDefault();
    }
}
