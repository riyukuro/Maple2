using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Error;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The KR rules of an Ophelia try that the server's grade tables do not hold (constants.xml, the client's texts).
public class ItemEnchantKrRulesTests {
    private const int OnyxId = 40100023, ChaosOnyxId = 40100024, FragmentId = 40100001;
    private TestGameSession test = null!;
    private Item gear = null!;

    private static ItemMetadata Material(int id, ItemTag tag) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 2, slotMax: 30000);
        return metadata with { Property = metadata.Property with { Tag = tag } };
    }

    private GameSession Login(int rarity, ItemEnchant enchant, int gearId = 11400001, int level = 50, int copies = 0, bool fullBag = false, int dearId = 0) {
        test = new TestGameSession();
        ItemMetadata gearMetadata = TestGameSession.Metadata(gearId, EquipSlot.CL, type: 1);
        gearMetadata = gearMetadata with { Limit = gearMetadata.Limit with { Level = level } };
        gear = test.Store(gearMetadata);
        if (dearId > 0) {
            ItemMetadata dearMetadata = TestGameSession.Metadata(dearId, EquipSlot.CL, type: 1);
            dear = test.Store(dearMetadata with { Limit = dearMetadata.Limit with { Level = 70 } });
        }
        List<Item> stored = Enumerable.Range(0, copies).Select(_ => test.Store(gearMetadata)).ToList();
        // With a full bag the stacks are of rarity 2, which a refund stack (rarity 1) does not join.
        int materialRarity = fullBag ? 2 : 1;
        test.Store(Material(OnyxId, ItemTag.Onix), amount: 30000, rarity: materialRarity);
        test.Store(Material(ChaosOnyxId, ItemTag.ChaosOnix), amount: 30000, rarity: materialRarity);
        test.Store(Material(FragmentId, ItemTag.CrystalPiece), amount: 30000, rarity: materialRarity);
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        // KR constants.xml.
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with {
            enchantSuccessBroadcastingLevel = 15,
            EnchantFailStackTakeMaxCount = 1000,
            EnchantEquipIngredientOpenLevel = 11,
            EnchantEquipIngredientOpenRank = 4,
        });
        if (fullBag) {
            // The three material stacks fill their tab.
            test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { bagSlotTabActiveSkillCount = [3, 0] });
        }
        GameSession session = test.Start();
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        item.Rarity = rarity;
        item.Enchant = enchant;
        copyUids = stored.Select(copy => copy.Uid).ToList();
        foreach (long uid in copyUids) {
            session.Item.Inventory.Get(uid)!.Rarity = rarity;
        }
        test.TakeSent();
        return session;
    }

    private List<long> copyUids = [];
    private Item dear = null!;

    private static int Held(GameSession session, ItemTag tag) => session.Item.Inventory.Find(tag).Sum(item => item.Amount);

    // ItemEnchantPacket.Failure: mode 11, uid, the item, int, int, long, then the charges gained.
    private static int? FailureGain(IEnumerable<byte[]> sent) {
        byte[]? packet = sent.LastOrDefault(p => p.Length > 3 && (SendOp) (p[0] | p[1] << 8) == SendOp.ItemEnchant && p[2] == 11);
        if (packet == null) {
            return null;
        }
        return new ByteReader(packet, packet.Length - 4).ReadInt();
    }

    // A failure adds its grade's charges up to the stock limit of 1000 (EnchantFailStackTakeMaxCount); the result
    // shows what was added. Grade 9 fails 60% of tries; a success puts the item back to 9.
    [Test]
    public void Ophelia_FailChargesStopAtTheStockLimit() {
        GameSession session = Login(4, new ItemEnchant(enchants: 9, charges: 999));
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        var gains = new List<int>();
        for (int i = 0; i < 60 && gains.Count < 2; i++) {
            item.Enchant!.Enchants = 9;
            Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
            test.TakeSent();
            Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
            if (item.Enchant.Enchants == 9) {
                gains.Add(FailureGain(test.TakeSent()) ?? -1);
            }
        }
        Assume.That(gains, Has.Count.EqualTo(2), "two failures in 60 tries at 40%");

        Assert.Multiple(() => {
            Assert.That(item.Enchant!.Charges, Is.EqualTo(1000));
            Assert.That(gains, Is.EqualTo(new[] { 1, 0 }));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // Below rarity 4 (EnchantEquipIngredientOpenRank) the grades from +11 ask for no copies: the stage asks for
    // none and the try goes ahead without them.
    [Test]
    public void Ophelia_BelowTheOpenRankNeedsNoCopies() {
        GameSession session = Login(3, new ItemEnchant(enchants: 10));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        byte[] stage = test.TakeSent().Last(p => (SendOp) (p[0] | p[1] << 8) == SendOp.ItemEnchant);
        // The stage ends with the copies required: item id, rarity, count.
        var tail = new ByteReader(stage, stage.Length - 10);
        Assert.Multiple(() => {
            Assert.That(tail.ReadInt(), Is.EqualTo(0));
            Assert.That(tail.ReadShort(), Is.EqualTo(0));
            Assert.That(tail.ReadInt(), Is.EqualTo(0));
        });

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        Assert.That(Held(session, ItemTag.Onix), Is.LessThan(30000));
    }

    // At rarity 4 the copies stay asked for.
    [Test]
    public void Ophelia_AtTheOpenRankNeedsCopies() {
        GameSession session = Login(4, new ItemEnchant(enchants: 10));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);
        Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000));
    }

    // A Peachy try takes the item's own price, and a tenth of what the tries took comes back.
    [TestCase(1)]
    [TestCase(3)]
    public void Ophelia_PaysBackNewPeachyExpAtTheItemsPrice(int tries) {
        GameSession session = Login(4, new ItemEnchant(enchants: 6), gearId: 11600001);
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Dictionary<ItemTag, int> price = Maple2.Server.Core.Formulas.Enchant.GetPeachyCost(item, 6).ToDictionary(c => c.Tag, c => c.Amount);
        Assert.That(price[ItemTag.Onix], Is.LessThan(604), "gloves cost less than the old price");
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Peachy, gear.Uid), Is.True);
        for (int i = 0; i < tries; i++) {
            Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        }
        int spent = 30000 - Held(session, ItemTag.Onix);
        Assert.That(spent, Is.EqualTo(tries * price[ItemTag.Onix]));
        Assert.That((item.Enchant!.EnchantExp, item.Enchant.Spent), Is.EqualTo((tries * 2500, new PeachySpent(tries * 2500,
            tries * price[ItemTag.Onix], tries * price[ItemTag.ChaosOnix], tries * price[ItemTag.CrystalPiece]))));

        int cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(item).Single(c => c.Tag == ItemTag.Onix).Amount;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000 - spent - cost + spent / 10));
        Assert.That((item.Enchant.EnchantExp, item.Enchant.Spent), Is.EqualTo((0, default(PeachySpent))));
    }

    // Exp made on a cheap item and moved to a dear one by an upgrade scroll gives back a tenth of what the cheap item's
    // tries took, not of the dear item's price.
    [Test]
    public void Ophelia_ExpMovedToADearerItemPaysBackWhatWasSpent() {
        GameSession session = Login(1, new ItemEnchant(enchants: 6), gearId: 11600001, level: 20, dearId: 15000001);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Peachy, gear.Uid), Is.True);
        for (int i = 0; i < 3; i++) {
            Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        }
        ItemTag[] tags = [ItemTag.Onix, ItemTag.ChaosOnix, ItemTag.CrystalPiece];
        Dictionary<ItemTag, int> spent = tags.ToDictionary(tag => tag, tag => 30000 - Held(session, tag));

        Item target = session.Item.Inventory.Get(gear.Uid)!;
        Item reward = session.Item.Inventory.Get(dear.Uid)!;
        reward.Rarity = 6;
        ItemExchangeScroll.CarryUpgrade(test.ServerTableMetadata.EnchantOptionTable, target, reward);
        Assert.That((reward.Enchant!.EnchantExp, reward.Enchant.Spent), Is.EqualTo((7500, target.Enchant!.Spent)));
        Assert.That(Maple2.Server.Core.Formulas.Enchant.GetPeachyCost(reward, 6).Single(c => c.Tag == ItemTag.Onix).Amount,
            Is.GreaterThan(10 * spent[ItemTag.Onix]), "the dear item's price would give back more than was spent");

        Dictionary<ItemTag, int> cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(reward).ToDictionary(c => c.Tag, c => c.Amount);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, dear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(dear.Uid), Is.True);

        Assert.Multiple(() => {
            foreach (ItemTag tag in tags) {
                Assert.That(Held(session, tag), Is.EqualTo(30000 - spent[tag] - cost.GetValueOrDefault(tag) + spent[tag] / 10), $"{tag}");
            }
            Assert.That((reward.Enchant!.EnchantExp, reward.Enchant.Spent), Is.EqualTo((0, default(PeachySpent))));
        });
    }

    // Fragments paid for in mesos were not taken from the bag: they are not among the spent materials.
    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [Test]
    public void Peachy_FragmentsPaidInMesosAreNotSpent() {
        GameSession session = Login(4, new ItemEnchant(enchants: 6));
        Assert.That(session.Item.Inventory.Consume([new IngredientInfo(ItemTag.CrystalPiece, 29995)]), Is.True);
        session.Currency.Meso = 1_000_000;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Peachy, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        PeachySpent spent = session.Item.Inventory.Get(gear.Uid)!.Enchant!.Spent;
        Assert.That(session.Currency.Meso, Is.LessThan(1_000_000));
        Assert.That((spent.Exp, spent.Onyx, spent.Crystal), Is.EqualTo((2500, 30000 - Held(session, ItemTag.Onix), 5)));
    }

    // A forced try takes nothing and gives nothing back; it clears the exp with its record.
    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void Force_ClearsTheExpAndWhatWasSpent(EnchantType type) {
        GameSession session = Login(4, new ItemEnchant(enchants: 6, enchantExp: 5000));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Peachy, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Spent.Exp, Is.EqualTo(2500));
        int onyx = Held(session, ItemTag.Onix);

        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid, force: true), Is.True);

        ItemEnchant enchant = session.Item.Inventory.Get(gear.Uid)!.Enchant!;
        Assert.That((enchant.Enchants, enchant.EnchantExp, enchant.Spent), Is.EqualTo((7, 0, default(PeachySpent))));
        Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(onyx));
    }

    // Exp made while every item cost the same (a stored item has only its total) and exp made since, on one item:
    // the old part comes back at the one price of that time, the new one by what it took, also after a save.
    [Test]
    public void Ophelia_PaysBackOldAndNewExpEachAtItsPrice() {
        GameSession session = Login(4, new ItemEnchant(enchants: 6, enchantExp: 5000), gearId: 11600001);
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Peachy, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        int spent = 30000 - Held(session, ItemTag.Onix);
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            session.Item.Inventory.Save(db);
        }
        using (Maple2.Database.Storage.GameStorage.Request db = test.Storage.Context()) {
            ItemEnchant stored = db.GetItem(gear.Uid)!.Enchant!;
            Assert.That((stored.EnchantExp, stored.OlderExp, stored.Spent.Exp, stored.Spent.Onyx), Is.EqualTo((7500, 5000, 2500, spent)));
            ItemEnchant copy = stored.Clone();
            Assert.That((copy.EnchantExp, copy.Spent), Is.EqualTo((7500, stored.Spent)));
        }

        int cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(item).Single(c => c.Tag == ItemTag.Onix).Amount;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000 - spent - cost + (2 * 604 + spent) / 10));
    }

    // Peachy exp of 7500 at grade 6 (2500 a try) is three tries of 604 onyx, 2 chaos onyx and 15 fragments: an
    // Ophelia try clears it and gives back a tenth, rounded down (181, 0, 4), on top of its own cost.
    [Test]
    public void Ophelia_ClearsPeachyExpAndGivesBackATenth() {
        GameSession session = Login(4, new ItemEnchant(enchants: 6, enchantExp: 7500));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Dictionary<ItemTag, int> cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(session.Item.Inventory.Get(gear.Uid)!)
            .ToDictionary(c => c.Tag, c => c.Amount);
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Assert.Multiple(() => {
            Assert.That(item.Enchant!.EnchantExp, Is.EqualTo(0));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000 - cost.GetValueOrDefault(ItemTag.Onix) + 181));
            Assert.That(Held(session, ItemTag.ChaosOnix), Is.EqualTo(30000 - cost.GetValueOrDefault(ItemTag.ChaosOnix)));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(30000 - cost.GetValueOrDefault(ItemTag.CrystalPiece) + 4));
            Assert.That(test.Errors, Is.Empty);
        });

        // Given back once: the next try has no exp left to pay back.
        int onyx = Held(session, ItemTag.Onix);
        cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(item).ToDictionary(c => c.Tag, c => c.Amount);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(onyx - cost.GetValueOrDefault(ItemTag.Onix)));
    }

    // The refund is stored with the try: with no session save after it (a crash) the rows hold the cleared exp, the
    // spent materials and the refund.
    [Test]
    public void Ophelia_TheRefundIsStoredWithTheClearedExp() {
        GameSession session = Login(4, new ItemEnchant(enchants: 6, enchantExp: 7500));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Dictionary<ItemTag, int> cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(session.Item.Inventory.Get(gear.Uid)!)
            .ToDictionary(c => c.Tag, c => c.Amount);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        int Stored(int itemId) {
            using var context = new Maple2.Database.Context.Ms2Context(test.Options);
            return context.Item.Where(row => row.ItemId == itemId && row.OwnerId == test.CharacterId).AsEnumerable().Sum(row => row.Amount);
        }
        using var stored = new Maple2.Database.Context.Ms2Context(test.Options);
        Assert.Multiple(() => {
            Assert.That(stored.Item.Single(row => row.Id == gear.Uid).Enchant!.EnchantExp, Is.EqualTo(0));
            Assert.That((Stored(OnyxId), Stored(FragmentId)), Is.EqualTo((30000 - cost.GetValueOrDefault(ItemTag.Onix) + 181,
                30000 - cost.GetValueOrDefault(ItemTag.CrystalPiece) + 4)));
        });
    }

    // A full bag: the refund stacks are mailed, each stored with the bag and the item (the price taken, the exp
    // cleared) in one save. With no session save after it (a crash) the rows hold the price taken, the exp cleared and
    // the mailed refund; before, the mail was written alone and the crash kept the exp and the price too.
    [Test]
    public void Ophelia_AFullBagMailsTheRefundWithThePrice() {
        GameSession session = Login(4, new ItemEnchant(enchants: 6, enchantExp: 7500), fullBag: true);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Dictionary<ItemTag, int> cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(session.Item.Inventory.Get(gear.Uid)!)
            .ToDictionary(c => c.Tag, c => c.Amount);
        Assert.That(session.Item.Inventory.FreeSlots(InventoryType.Consumable), Is.EqualTo(0));
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        Assert.That(session.Item.Inventory.Find(ItemTag.Onix).Count(), Is.EqualTo(1), "one stack: the refund was mailed");
        Assert.That(test.Errors, Is.Empty);

        using var context = new Maple2.Database.Context.Ms2Context(test.Options);
        long[] mails = context.Mail.Where(mail => mail.ReceiverId == test.CharacterId).Select(mail => mail.Id).ToArray();
        // A mail's id can be the character's: a mailed row has no slot, a bag row has one.
        int Stored(int itemId, bool mailed) => context.Item
            .Where(row => row.ItemId == itemId && (mailed ? mails.Contains(row.OwnerId) && row.Slot < 0 : row.OwnerId == test.CharacterId && row.Slot >= 0))
            .AsEnumerable().Sum(row => row.Amount);
        Assert.Multiple(() => {
            Assert.That((Stored(OnyxId, false), Stored(OnyxId, true)), Is.EqualTo((30000 - cost.GetValueOrDefault(ItemTag.Onix), 181)));
            Assert.That((Stored(FragmentId, false), Stored(FragmentId, true)), Is.EqualTo((30000 - cost.GetValueOrDefault(ItemTag.CrystalPiece), 4)));
            Assert.That(context.Item.Single(row => row.Id == gear.Uid).Enchant!.EnchantExp, Is.EqualTo(0));
        });
    }

    // With no field the refund items cannot be made: the try goes on, but the Peachy exp stays on the item
    // instead of being cleared with nothing given back.
    [Test]
    public void Ophelia_KeepsPeachyExpWhenTheRefundCannotBeMade() {
        GameSession session = Login(4, new ItemEnchant(enchants: 6, enchantExp: 7500));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Dictionary<ItemTag, int> cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(session.Item.Inventory.Get(gear.Uid)!)
            .ToDictionary(c => c.Tag, c => c.Amount);
        test.TakeSent();
        session.Field = null;

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Assert.Multiple(() => {
            Assert.That(item.Enchant!.EnchantExp, Is.EqualTo(7500));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000 - cost.GetValueOrDefault(ItemTag.Onix)));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(30000 - cost.GetValueOrDefault(ItemTag.CrystalPiece)));
        });
    }

    // KMS2 asks for one copy at +10 (the stage's required count), two from +11.
    [Test]
    public void Ophelia_TenNeedsOneCopy() {
        GameSession session = Login(6, new ItemEnchant(enchants: 10));
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        byte[] stage = test.TakeSent().Last(p => (SendOp) (p[0] | p[1] << 8) == SendOp.ItemEnchant);
        var tail = new ByteReader(stage, stage.Length - 10);
        Assert.Multiple(() => {
            Assert.That(tail.ReadInt(), Is.EqualTo(gear.Id));
            Assert.That(tail.ReadShort(), Is.EqualTo(6));
            Assert.That(tail.ReadInt(), Is.EqualTo(1));
        });
    }

    // At +10 the base rate is the 30% cap: the needed copy is taken, a copy past it gets the smith's
    // excess_fodder line (EnchantFail event 5) and is not added.
    [Test]
    public void Ophelia_ACopyPastTheCapGetsExcessFodder() {
        GameSession session = Login(6, new ItemEnchant(enchants: 10), copies: 2);
        test.SetServerTable(new ScriptEventConditionTable(new Dictionary<ScriptEventType, Dictionary<int, ScriptEventConditionMetadata>> {
            [ScriptEventType.EnchantFail] = new() {
                [5] = new ScriptEventConditionMetadata(5, ScriptEventType.EnchantFail, ItemEnchantError.excess_fodder, 0, [], 0,
                    EnchantDamageType.None, EnchantResult.None),
            },
        }));
        session.NpcScript = new NpcScriptManager(session, [new CinematicEventScript(5, [new ScriptContent("excess", "", "")])]);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();

        Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], add: true), Is.True);
        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ItemEnchant }));

        Assert.Multiple(() => {
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[1], add: true), Is.False);
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.NpcTalk }));
        });
    }

    // The onyx for a level 70 rarity 6 two-hand weapon at +10: 1908 x 2 x 5.7075 = 21780 in KMS2.
    [Test]
    public void Ophelia_TenOnyxForATwoHandAtLevel70() {
        GameSession session = Login(6, new ItemEnchant(enchants: 10), gearId: 15000001, level: 70);
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Assume.That(item.Type.IsGreatsword, Is.True);
        Assert.That(Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(item).Single(c => c.Tag == ItemTag.Onix).Amount, Is.EqualTo(21780));
    }

    // The copies a grade asks for are the staged item's own id at its own rarity; the client lists only those as
    // catalysts (UIItemEnchantDialog::FUN_1419c9260). At +11 two of them make the try go ahead and are used up,
    // a copy of another rarity is refused.
    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void FromEleven_CopiesOfTheSameIdAndRarityAreTaken(EnchantType type) {
        GameSession session = Login(4, new ItemEnchant(enchants: 11), copies: 3);
        session.Item.Inventory.Get(copyUids[2])!.Rarity = 5;
        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.True);
        byte[] stage = test.TakeSent().Last(p => (SendOp) (p[0] | p[1] << 8) == SendOp.ItemEnchant);
        var tail = new ByteReader(stage, stage.Length - 10);
        Assert.Multiple(() => {
            Assert.That(tail.ReadInt(), Is.EqualTo(gear.Id));
            Assert.That(tail.ReadShort(), Is.EqualTo(4));
            Assert.That(tail.ReadInt(), Is.EqualTo(2));
        });

        Assert.Multiple(() => {
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[2], true), Is.False);
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], true), Is.True);
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[1], true), Is.True);
        });
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(copyUids[0]), Is.Null);
            Assert.That(session.Item.Inventory.Get(copyUids[1]), Is.Null);
            Assert.That(session.Item.Inventory.Get(copyUids[2]), Is.Not.Null);
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // The client lists as copies only items that are not locked or unlocking and not the staged item itself
    // (UIItemEnchantDialog::FUN_1419c9260, CItem::FUN_140528e20: lock state 1, or state 0 with the unlock time
    // ahead). The server refused none of them, so a locked item, or the staged item itself, was used up.
    [Test]
    public void FromEleven_ALockedCopyOrTheStagedItemIsRefused() {
        GameSession session = Login(4, new ItemEnchant(enchants: 11), copies: 3);
        session.Item.Inventory.Get(copyUids[0])!.IsLocked = true;
        session.Item.Inventory.Get(copyUids[1])!.UnlockTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();

        Assert.Multiple(() => {
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], true), Is.False, "locked");
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[1], true), Is.False, "unlocking");
            Assert.That(session.ItemEnchant.UpdateFodder(gear.Uid, true), Is.False, "the staged item");
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[2], true), Is.True);
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.ItemEnchant }));
        });
    }

    // A copy locked after it was added is not used up: the try is refused as for a copy no longer held, with
    // lack_ingredient once (ConsumeMaterial's; the client shows a notice per packet, OnItemEnchant mode 12,
    // scenestategame.cpp:6187-6199), and every copy and the item's grade stay.
    [Test]
    public void FromEleven_ACopyLockedAfterItWasAddedIsNotUsed() {
        GameSession session = Login(4, new ItemEnchant(enchants: 11), copies: 2);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], true), Is.True);
        Assert.That(session.ItemEnchant.UpdateFodder(copyUids[1], true), Is.True);
        session.Item.Inventory.Get(copyUids[1])!.IsLocked = true;
        int onyx = Held(session, ItemTag.Onix);
        test.TakeSent();

        session.ItemEnchant.Enchant(gear.Uid);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(copyUids[0]), Is.Not.Null);
            Assert.That(session.Item.Inventory.Get(copyUids[1]), Is.Not.Null);
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(onyx));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(11));
            string lack = System.Convert.ToHexString(ItemEnchantPacket.Error(ItemEnchantError.s_itemenchant_lack_ingredient).ToArray());
            Assert.That(test.TakeSent().Select(System.Convert.ToHexString), Is.EqualTo(new[] { lack }));
        });
    }

    // An expired copy is not one the client lists (PC::CanUseItem refuses an expired item, CItem::FUN_140528980):
    // adding it is refused.
    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void FromEleven_AnExpiredCopyIsRefused(EnchantType type) {
        GameSession session = Login(4, new ItemEnchant(enchants: 11), copies: 3);
        session.Item.Inventory.Get(copyUids[2])!.ExpiryTime = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.True);
        test.TakeSent();

        Assert.Multiple(() => {
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[2], true), Is.False);
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], true), Is.True);
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[1], true), Is.True);
        });
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        Assert.That(session.Item.Inventory.Get(copyUids[2]), Is.Not.Null);
    }

    // A copy that expires after it was added fails the check before the try: the onyx, chaos onyx and fragments
    // stay, the copies stay, and the try answers lack_ingredient (the inventory will not consume an expired item, so
    // nothing may be taken before it).
    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void FromEleven_ACopyThatExpiredSinceItWasAddedTakesNothing(EnchantType type) {
        GameSession session = Login(4, new ItemEnchant(enchants: 11), copies: 2);
        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.True);
        Assert.Multiple(() => {
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], true), Is.True);
            Assert.That(session.ItemEnchant.UpdateFodder(copyUids[1], true), Is.True);
        });
        session.Item.Inventory.Get(copyUids[1])!.ExpiryTime = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeSeconds();
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);
        Assert.Multiple(() => {
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000));
            Assert.That(Held(session, ItemTag.ChaosOnix), Is.EqualTo(30000));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(30000));
            Assert.That(session.Item.Inventory.Get(copyUids[0]), Is.Not.Null);
            Assert.That(session.Item.Inventory.Get(copyUids[1]), Is.Not.Null);
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(11));
        });
    }

    // An enchant at +10 sent twice with its one copy: the first takes the copy and its catalysts; the copy cannot be
    // added again (it is gone), and the second enchant is refused for the missing copy, with nothing more taken.
    [Test]
    public void Ophelia_TheSameCopyTwiceIsTakenOnce() {
        GameSession session = Login(6, new ItemEnchant(enchants: 10), copies: 1);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Dictionary<ItemTag, int> cost = Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(session.Item.Inventory.Get(gear.Uid)!)
            .ToDictionary(c => c.Tag, c => c.Amount);
        Assert.That(session.ItemEnchant.UpdateFodder(copyUids[0], add: true), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        int onyx = Held(session, ItemTag.Onix);

        bool readded = session.ItemEnchant.UpdateFodder(copyUids[0], add: true);
        bool again = session.ItemEnchant.Enchant(gear.Uid);

        Assert.Multiple(() => {
            Assert.That(readded, Is.False);
            Assert.That(again, Is.False);
            Assert.That(session.Item.Inventory.Get(copyUids[0]), Is.Null);
            Assert.That(onyx, Is.EqualTo(30000 - cost.GetValueOrDefault(ItemTag.Onix)));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(onyx));
        });
    }

    // The announcement of a high grade goes through the World server. Without it the enchant still ends as usual: its
    // result is sent and the item is stored. Before, the failure ended the handler before the result.
    [Test]
    public void ASuccessWhoseAnnouncementFails_StillEnds() {
        GameSession session = Login(4, new ItemEnchant(enchants: 0));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { enchantSuccessBroadcastingLevel = 1 });
        int asked = 0;
        test.World.ChatDelivery = _ => {
            asked++;
            throw new Grpc.Core.RpcException(new Grpc.Core.Status(Grpc.Core.StatusCode.Unavailable, "down"));
        };
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();

        Assert.That(() => session.ItemEnchant.Enchant(gear.Uid), Throws.Nothing);

        Assert.Multiple(() => {
            Assert.That(item.Enchant!.Enchants, Is.EqualTo(1));
            Assert.That(asked, Is.EqualTo(1));
            Assert.That(test.TakeSent().Select(TestGameSession.Op), Has.Member(SendOp.ItemEnchant));
        });
    }
}
