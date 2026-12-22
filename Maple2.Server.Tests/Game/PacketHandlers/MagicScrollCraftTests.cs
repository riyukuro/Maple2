using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// EnchantScroll 4: a magic scroll recipe of the mastery window's scroll tab. Synthetic recipe in the shape of
// the KR rows: one tagged ingredient, a meso price and a reward scroll.
public class MagicScrollCraftTests {
    private const int RecipeId = 20994101;
    private const int ScrollId = 31001033;
    private const int StoneId = 33000160;
    private const int OtherStoneId = 33000279; // another item with the same tag
    private const int Meso = 50000;

    private TestGameSession test = null!;

    private static ItemMetadata Stone(int id) {
        ItemMetadata metadata = TestGameSession.Metadata(id, slotMax: 99999);
        return metadata with { Property = metadata.Property with { Tag = ItemTag.CharmStone } };
    }

    private GameSession Start(int stones, int otherStones, long meso, ItemComponent[]? required = null, int recipeType = 1, int slot = 1) {
        test = new TestGameSession();
        test.Register(TestGameSession.Metadata(ScrollId));
        if (stones > 0) test.Store(Stone(StoneId), stones);
        if (otherStones > 0) test.Store(Stone(OtherStoneId), otherStones);
        test.Register(Stone(StoneId));
        test.SetTable(new EnchantScrollRecipeTable(new Dictionary<int, EnchantScrollRecipeTable.Entry> {
            [RecipeId] = new(RecipeId, recipeType, slot, new ItemComponent(ScrollId, 4, 1, ItemTag.None), Meso,
                required ?? [new ItemComponent(StoneId, 4, 2000, ItemTag.CharmStone)], []),
        }));
        GameSession session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        session.Currency.Meso = meso;
        test.TakeSent();
        return session;
    }

    private void Craft(GameSession session, int recipeId = RecipeId) {
        new EnchantScrollHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(4);
            writer.WriteInt(recipeId);
        }));
    }

    private static int Count(GameSession session, int itemId) => session.Item.Inventory.Find(itemId).Sum(item => item.Amount);

    // The scroll tab is there only with MagicScroll01 on and each sub-tab (recipeType 1-4) only with its own
    // feature: with either off no scroll is made and nothing is paid.
    [TestCase(1, "MagicScroll01", ExpectedResult = 0)]
    [TestCase(1, "EnchantScrollTab01", ExpectedResult = 0)]
    [TestCase(2, "RestoreScrollTab01", ExpectedResult = 0)]
    [TestCase(3, "FractoScrollTab01", ExpectedResult = 0)]
    [TestCase(4, "ProtectedScrollTab01", ExpectedResult = 0)]
    [TestCase(2, "EnchantScrollTab01", ExpectedResult = 1)] // another sub-tab's feature
    public int Craft_NeedsTheTabFeatures(int recipeType, string feature) => Craft(recipeType, 1, feature);

    // Slots 7-10 are on the tab only with EnchantExpansion01 on (the slot is capped at 6 without it).
    [TestCase(7, ExpectedResult = 0)]
    [TestCase(10, ExpectedResult = 0)]
    [TestCase(6, ExpectedResult = 1)]
    public int Craft_OfAnExpansionSlotNeedsTheFeature(int slot) => Craft(1, slot, "EnchantExpansion01");

    private int Craft(int recipeType, int slot, string feature) {
        GameSession session = Start(2000, 0, Meso, recipeType: recipeType, slot: slot);
        test.SetFeaturesOff(feature);

        Craft(session);

        Assert.That(session.Currency.Meso, Is.EqualTo(Count(session, ScrollId) == 0 ? Meso : 0));
        return Count(session, ScrollId);
    }

    // The client counts the ingredient by its tag: stones of either id pay for it.
    [Test]
    public void Craft_PaysWithTaggedItemsAndGivesTheScroll() {
        GameSession session = Start(1500, 1000, Meso + 7);

        Craft(session);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(Count(session, StoneId) + Count(session, OtherStoneId), Is.EqualTo(500));
        Assert.That(session.Currency.Meso, Is.EqualTo(7));
        Assert.That(Count(session, ScrollId), Is.EqualTo(1));
        // Mode 4: i32 count, then i32 id and u16 rank per item.
        byte[] reply = test.TakeSent().Single(packet => TestGameSession.Op(packet) == SendOp.EnchantScroll);
        Assert.That(reply, Has.Length.EqualTo(13));
        Assert.That(reply[2], Is.EqualTo(4));
        Assert.That(BitConverter.ToInt32(reply, 3), Is.EqualTo(1));
        Assert.That(BitConverter.ToInt32(reply, 7), Is.EqualTo(ScrollId));
        Assert.That(BitConverter.ToInt16(reply, 11), Is.EqualTo(4));
    }

    [TestCase(1999, Meso)] // one stone short
    [TestCase(2000, Meso - 1)] // one meso short
    public void Craft_ShortOfStonesOrMesoGivesNothing(int stones, long meso) {
        GameSession session = Start(stones, 0, meso);

        Craft(session);

        Assert.That(Count(session, StoneId), Is.EqualTo(stones));
        Assert.That(session.Currency.Meso, Is.EqualTo(meso));
        Assert.That(Count(session, ScrollId), Is.EqualTo(0));
        Assert.That(test.TakeSent().Exists(packet => TestGameSession.Op(packet) == SendOp.EnchantScroll), Is.False);
    }

    // Two rows with the same tag need a stone each: 10 stones do not pay for 6 + 6.
    [TestCase(10, 10)]
    [TestCase(12, 0)]
    public void Craft_RowsSharingATagNeedTheirOwnStones(int stones, int left) {
        ItemComponent[] required = [new ItemComponent(StoneId, 4, 6, ItemTag.CharmStone), new ItemComponent(StoneId, 4, 6, ItemTag.CharmStone)];
        GameSession session = Start(stones, 0, Meso, required);

        Craft(session);

        Assert.That(Count(session, StoneId), Is.EqualTo(left));
        Assert.That(Count(session, ScrollId), Is.EqualTo(left == 0 ? 1 : 0));
        Assert.That(session.Currency.Meso, Is.EqualTo(left == 0 ? 0 : Meso));
    }

    // The client does not count a locked stack or one still unlocking (and the server must not take one):
    // 1500 free stones and 1000 locked ones do not pay for 2000.
    [TestCase(false)]
    [TestCase(true)]
    public void Craft_ALockedStackIsNotTaken(bool unlocking) {
        GameSession session = Start(1500, 1000, Meso);
        Item locked = session.Item.Inventory.Find(OtherStoneId).Single();
        if (unlocking) {
            locked.UnlockTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        } else {
            locked.IsLocked = true;
        }

        Craft(session);

        Assert.That(Count(session, StoneId), Is.EqualTo(1500));
        Assert.That(Count(session, OtherStoneId), Is.EqualTo(1000));
        Assert.That(session.Currency.Meso, Is.EqualTo(Meso));
        Assert.That(Count(session, ScrollId), Is.EqualTo(0));
    }

    // Without a field no reward can be made, so nothing is taken.
    [Test]
    public void Craft_WithoutAFieldTakesNothing() {
        GameSession session = Start(2000, 0, Meso);
        session.Field = null;

        Craft(session);

        Assert.That(Count(session, StoneId), Is.EqualTo(2000));
        Assert.That(session.Currency.Meso, Is.EqualTo(Meso));
    }

    [Test]
    public void Craft_OfAnUnknownRecipeGivesNothing() {
        GameSession session = Start(2000, 0, Meso);

        Craft(session, RecipeId + 1);

        Assert.That(Count(session, StoneId), Is.EqualTo(2000));
        Assert.That(Count(session, ScrollId), Is.EqualTo(0));
    }

    // The KR row shape; the client drops a row without a reward scroll and one its filter refuses.
    [Test]
    public void Ingest_ReadsTheRecipeRows() {
        var document = new XmlDocument();
        document.LoadXml("<ms2>"
            + "<recipe id=\"20994101\" recipeType=\"1\" slot=\"3\" rewardScroll=\"31001033,4,1\" requireMeso=\"50000\" "
            + "requireItem1=\"33000160:CharmStone,4,2000\" requireItem2=\"33000161:ProtectStone,4,2000\" requireItem3=\"\" "
            + "requireItem4=\"\" requireItem5=\"\" rewardItem1=\"\" rewardItem2=\"\" rewardItem3=\"\" rewardItem4=\"\" rewardItem5=\"\" feature=\"A\" />"
            + "<recipe id=\"20994102\" recipeType=\"1\" slot=\"3\" rewardScroll=\"\" requireMeso=\"1\" feature=\"A\" />"
            + "<recipe id=\"20994103\" recipeType=\"1\" slot=\"3\" rewardScroll=\"31001034,4,1\" requireMeso=\"1\" feature=\"B\" />"
            + "</ms2>");

        Dictionary<int, EnchantScrollRecipeTable.Entry> rows = TableMapper.ReadEnchantScrollRecipes(document, node => node.GetAttribute("feature") == "A");

        Assert.That(rows.Keys, Is.EqualTo(new[] { 20994101 }));
        EnchantScrollRecipeTable.Entry row = rows[20994101];
        Assert.That(row.RewardScroll, Is.EqualTo(new ItemComponent(31001033, 4, 1, ItemTag.None)));
        Assert.That(row.RequiredMeso, Is.EqualTo(50000));
        Assert.That(row.Slot, Is.EqualTo(3));
        Assert.That(row.RequiredItems, Is.EqualTo(new[] {
            new ItemComponent(33000160, 4, 2000, ItemTag.CharmStone),
            new ItemComponent(33000161, 4, 2000, ItemTag.ProtectStone),
        }));
        Assert.That(row.RewardItems, Is.Empty);
    }

    private long StoredMeso() {
        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        return context.Character.AsNoTracking().Single(character => character.Id == test.CharacterId).Currency.Meso;
    }

    // The meso and the stones are stored taken in one save at the craft, before the scroll's row is made. Before,
    // both were taken in memory only until the session save while the scroll's row was stored at once: a crash in
    // between kept the scroll and gave the price back.
    [Test]
    public void Craft_StoresThePriceBeforeTheScroll() {
        GameSession session = Start(3000, 0, Meso + 7);
        long stoneUid = session.Item.Inventory.Find(StoneId).Single().Uid;

        Craft(session);

        Assert.Multiple(() => {
            Assert.That(Count(session, ScrollId), Is.EqualTo(1));
            Assert.That(test.Row(stoneUid)?.Amount, Is.EqualTo(1000), "the stones are stored taken at the craft");
            Assert.That(StoredMeso(), Is.EqualTo(7), "the meso is stored taken at the craft");
        });
    }

    // A refused save takes nothing and gives nothing; the meso comes back.
    [Test]
    public void Craft_RefusedSave_GivesNothing() {
        GameSession session = Start(3000, 0, Meso + 7);
        test.FailSave = _ => true;

        Craft(session);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(Count(session, ScrollId), Is.Zero);
            Assert.That(Count(session, StoneId), Is.EqualTo(3000));
            Assert.That(session.Currency.Meso, Is.EqualTo(Meso + 7));
        });
    }

    // The scroll's row cannot be written: the stones and the meso stay, in the database too, and the next craft gives
    // one scroll. Before, the price was stored first and the scroll was lost.
    [Test]
    public void Craft_TheScrollIsNotStored_ThePriceStays() {
        GameSession session = Start(3000, 0, Meso + 7);
        long stoneUid = session.Item.Inventory.Find(StoneId).Single().Uid;
        test.FailSave = TestGameSession.NewItem(ScrollId);

        Craft(session);
        test.FailSave = null;

        Assert.Multiple(() => {
            Assert.That(Count(session, ScrollId), Is.Zero);
            Assert.That(Count(session, StoneId), Is.EqualTo(3000));
            Assert.That(test.Row(stoneUid)?.Amount, Is.EqualTo(3000));
            Assert.That(session.Currency.Meso, Is.EqualTo(Meso + 7));
        });

        Craft(session);
        Craft(session); // too few stones and mesos for another

        Assert.Multiple(() => {
            Assert.That(Count(session, ScrollId), Is.EqualTo(1));
            Assert.That(test.Row(stoneUid)?.Amount, Is.EqualTo(1000));
            Assert.That(StoredMeso(), Is.EqualTo(7));
        });
    }
}
