using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The enchant request itself: what a refusal leaves, and a request that follows a result without a new stage.
public class ItemEnchantRefusalTests {
    private TestGameSession test = null!;
    private Item gear = null!;

    private static ItemMetadata Material(int id, ItemTag tag) {
        ItemMetadata metadata = TestGameSession.Metadata(id, type: 2, slotMax: 30000);
        return metadata with { Property = metadata.Property with { Tag = tag } };
    }

    private GameSession Login(int onyx, int chaosOnyx, int fragments, long meso) {
        test = new TestGameSession();
        ItemMetadata gearMetadata = TestGameSession.Metadata(11400001, EquipSlot.CL, type: 1);
        gear = test.Store(gearMetadata with { Limit = gearMetadata.Limit with { Level = 50 } });
        if (onyx > 0) {
            test.Store(Material(40100001, ItemTag.Onix), amount: onyx);
        }
        if (chaosOnyx > 0) {
            test.Store(Material(40100002, ItemTag.ChaosOnix), amount: chaosOnyx);
        }
        if (fragments > 0) {
            test.Store(Material(40100003, ItemTag.CrystalPiece), amount: fragments);
        }
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        test.SetServerTable(test.ServerTableMetadata.ConstantsTable with { enchantSuccessBroadcastingLevel = 15 });
        GameSession session = test.Start();
        session.Item.Inventory.Get(gear.Uid)!.Rarity = 4;
        session.Currency.Meso = meso;
        test.TakeSent();
        return session;
    }

    private static int Held(GameSession session, ItemTag tag) => session.Item.Inventory.Find(tag).Sum(item => item.Amount);

    private Dictionary<ItemTag, int> Cost(GameSession session) {
        return Maple2.Server.Core.Formulas.Enchant.GetEnchantCost(session.Item.Inventory.Get(gear.Uid)!)
            .ToDictionary(cost => cost.Tag, cost => cost.Amount);
    }

    // An item with a time limit is not staged, for either kind (the client lists and stages none:
    // itemenchantlimittable.cpp:194 refuses any item whose expiry is set): s_itemenchant_invalid_item.
    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void Stage_TimedItemRefused(EnchantType type) {
        GameSession session = Login(30000, 30000, 30000, 1000000);
        session.Item.Inventory.Get(gear.Uid)!.ExpiryTime = System.DateTimeOffset.UtcNow.AddDays(7).ToUnixTimeSeconds();

        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.False);

        byte[] refusal = Maple2.Server.Game.Packets.ItemEnchantPacket.Error(Maple2.Model.Error.ItemEnchantError.s_itemenchant_invalid_item).ToArray();
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.ItemEnchant), Is.EqualTo(new[] { refusal }));
        Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant?.Enchants ?? 0, Is.EqualTo(0));
    }

    // The row of the gear's subtype (enchantlimittable.xml, itemenchantlimittable.cpp:199): no row, or the item's
    // required level (50) outside the band, is not staged (s_itemenchant_invalid_item); inside it is.
    [TestCase(false, 20, 99, false)]
    [TestCase(true, 60, 99, false)]
    [TestCase(true, 20, 49, false)]
    [TestCase(true, 50, 50, true)]
    public void Stage_BySlotRow(bool hasRow, int minLevel, int maxLevel, bool staged) {
        GameSession session = Login(30000, 30000, 30000, 1000000);
        var slots = new Dictionary<int, EnchantLimitTable.Limit> { [30] = new(20, 99, 15) };
        if (hasRow) {
            slots[14] = new EnchantLimitTable.Limit(minLevel, maxLevel, 15); // 11400001: the client's subtype 14
        }
        test.SetServerTable(new EnchantLimitTable(slots));

        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.EqualTo(staged));

        byte[] refusal = Maple2.Server.Game.Packets.ItemEnchantPacket.Error(Maple2.Model.Error.ItemEnchantError.s_itemenchant_invalid_item).ToArray();
        Assert.That(test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.ItemEnchant).Contains(refusal, new BytesEqual()), Is.EqualTo(!staged));
    }

    // The row is the client's equip subtype, the id's digits (GearScoreRules.SubType), not the server pack's: KR Live
    // has subtype 0 for the Cruelty Throwing Star 13400021 (34 in the client), and no row is 0, so it was refused
    // while the client listed it.
    [TestCase(0)]
    [TestCase(16)]
    [TestCase(34)]
    public void Stage_ReadsTheClientSubtypeOfTheId(int packSubType) {
        test = new TestGameSession();
        ItemMetadata starMetadata = TestGameSession.Metadata(13400021, EquipSlot.LH, type: 1);
        Item star = test.Store(starMetadata with {
            Limit = starMetadata.Limit with { Level = 50 },
            Property = starMetadata.Property with { SubType = packSubType },
        });
        test.SetServerTable(new EnchantOptionTable(new Dictionary<int, EnchantOptionMetadata>()));
        GameSession session = test.Start();
        session.Item.Inventory.Get(star.Uid)!.Rarity = 4;
        test.TakeSent();
        test.SetServerTable(new EnchantLimitTable(new Dictionary<int, EnchantLimitTable.Limit> { [34] = new(50, 99, 15) }));

        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, star.Uid), Is.True);
    }

    private sealed class BytesEqual : IEqualityComparer<byte[]> {
        public bool Equals(byte[]? a, byte[]? b) => a != null && b != null && a.SequenceEqual(b);
        public int GetHashCode(byte[] bytes) => bytes.Length;
    }

    // A catalyst is lacking: nothing is taken and the grade stays.
    [TestCase(0, 30000, 30000, 0)] // no onyx
    [TestCase(30000, 30000, 0, 0)] // no fragments and no meso for them
    public void Ophelia_LackingACatalystTakesNothing(int onyx, int chaosOnyx, int fragments, long meso) {
        GameSession session = Login(onyx, chaosOnyx, fragments, meso);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Assert.That(Cost(session)[ItemTag.Onix], Is.GreaterThan(0));
        Assert.That(Cost(session)[ItemTag.CrystalPiece], Is.GreaterThan(0));
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);

        Assert.Multiple(() => {
            Assert.That(test.TakeSentOps(), Has.No.Member(SendOp.ItemInventory).And.No.Member(SendOp.Meso));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(onyx));
            Assert.That(Held(session, ItemTag.ChaosOnix), Is.EqualTo(chaosOnyx));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(fragments));
            Assert.That(session.Currency.Meso, Is.EqualTo(meso));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(0));
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A spend on another thread while the catalysts are taken (every meso left goes at the first item packet): the
    // fragment fee was taken first, so only what was left over could go and the try is made. Before, the fee was
    // looked at, the catalysts were taken and then the fee; that take threw on the short balance with the
    // catalysts gone.
    // The global client has no price in mesos for fragments: Global/ItemRuleTests.
    [KmsClientOnly]
    [Test]
    public void Ophelia_TheFragmentFeeIsTakenBeforeTheCatalysts() {
        GameSession session = Login(30000, 30000, 0, 0);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        long fee = Maple2.Model.Validators.ItemEnchantRules.CrystalFragmentShortfallFee(Cost(session)[ItemTag.CrystalPiece], 0);
        Assert.That(fee, Is.GreaterThan(0));
        session.Currency.Meso = fee + 50;
        test.TakeSent();
        long spent = -1;
        test.OnSend = packet => {
            if (spent >= 0 || TestGameSession.Op(packet) != SendOp.ItemInventory) {
                return;
            }
            long left = session.Currency.Meso;
            spent = session.Currency.TryTakeMeso(left, notify: false) ? left : 0;
        };

        Assert.DoesNotThrow(() => session.ItemEnchant.Enchant(gear.Uid));

        Assert.Multiple(() => {
            Assert.That(spent, Is.EqualTo(50));
            Assert.That(session.Currency.Meso, Is.EqualTo(0));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(1));
        });
    }

    // An item that is not the staged one, and a request with nothing staged: nothing is taken.
    [Test]
    public void Ophelia_OfAnItemThatIsNotStagedTakesNothing() {
        GameSession session = Login(30000, 30000, 30000, 0);

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid + 1), Is.False);

        Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(30000));
        Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(0));
    }

    // Two requests in a row on one staged item (grades 0 and 1 always succeed): each pays its own grade's cost,
    // and the result is the last packet of each.
    [Test]
    public void Ophelia_TwiceOnOneStagePaysEachGradesCost() {
        GameSession session = Login(30000, 30000, 30000, 0);
        // Grade 2 to 3 always succeeds, and grade 3 costs more than grade 2; the second roll may fail, its cost is paid
        // either way.
        session.Item.Inventory.Get(gear.Uid)!.Enchant = new ItemEnchant(enchants: 2);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();
        Dictionary<ItemTag, int> first = Cost(session);

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        List<SendOp> ops = test.TakeSentOps().ToList();
        Assert.That(ops[^1], Is.EqualTo(SendOp.ItemEnchant));
        Assert.That(ops.Take(ops.Count - 1), Is.All.EqualTo(SendOp.ItemInventory));
        Dictionary<ItemTag, int> second = Cost(session);
        Assert.That(second[ItemTag.Onix], Is.Not.EqualTo(first[ItemTag.Onix]), "the two grades cost the same");

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.InRange(3, 4));
            foreach (ItemTag tag in new[] { ItemTag.Onix, ItemTag.ChaosOnix, ItemTag.CrystalPiece }) {
                Assert.That(Held(session, tag), Is.EqualTo(30000 - first.GetValueOrDefault(tag) - second.GetValueOrDefault(tag)), tag.ToString());
            }
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A success that reaches the last grade: there is no next grade to price, nothing stays staged, and a
    // request that follows is refused without a change.
    [Test]
    public void Ophelia_SuccessToTheLastGradeLeavesNothingStaged() {
        GameSession session = Login(30000, 30000, 30000, 0);
        session.Item.Inventory.Get(gear.Uid)!.Enchant = new ItemEnchant(enchants: 14);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid, force: true), Is.True);

        Assert.Multiple(() => {
            Assert.That(test.TakeSentOps().Last(), Is.EqualTo(SendOp.ItemEnchant));
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(15));
            Assert.That(session.ItemEnchant.Type, Is.EqualTo(EnchantType.None));
            Assert.That(test.Errors, Is.Empty);
        });

        Assert.That(session.ItemEnchant.Enchant(gear.Uid, force: true), Is.False);
        Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(15));
    }

    // The second request finds too little left for its grade: the first result stays, nothing more is taken.
    [Test]
    public void Ophelia_TheSecondRequestWithoutItsCostTakesNothing() {
        GameSession session = Login(30000, 30000, 30000, 0);
        Assert.That(session.ItemEnchant.StageItem(EnchantType.Ophelia, gear.Uid), Is.True);
        int onyx = Cost(session)[ItemTag.Onix];
        Item stack = session.Item.Inventory.Find(ItemTag.Onix).Single();
        Assert.That(session.Item.Inventory.Consume(stack.Uid, 30000 - onyx), Is.True);

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        int chaosOnyx = Held(session, ItemTag.ChaosOnix);
        int fragments = Held(session, ItemTag.CrystalPiece);
        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);

        Assert.Multiple(() => {
            Assert.That(session.Item.Inventory.Get(gear.Uid)!.Enchant!.Enchants, Is.EqualTo(1));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(0));
            Assert.That(Held(session, ItemTag.ChaosOnix), Is.EqualTo(chaosOnyx));
            Assert.That(Held(session, ItemTag.CrystalPiece), Is.EqualTo(fragments));
        });
    }

    // The staged cost and rate are those of the grade at the stage. An enchant scroll that raises the staged item
    // (EnchantScrollHandler writes the grade onto the same item) leaves them stale: a +0 stage's 100% rate and +0
    // cost would carry the +9 item's try. The request after the change stages the item again at its grade, takes
    // nothing and makes no try; the next one pays and rolls as a +9 stage does.
    [TestCase(EnchantType.Ophelia)]
    [TestCase(EnchantType.Peachy)]
    public void AGradeChangedSinceTheStage_StagesItAgain_AndMakesNoTry(EnchantType type) {
        GameSession session = Login(30000, 30000, 30000, 1000000);
        Item item = session.Item.Inventory.Get(gear.Uid)!;
        Assert.That(session.ItemEnchant.StageItem(type, gear.Uid), Is.True);
        Dictionary<ItemTag, int> stagedCost = Cost(session);
        item.Enchant = new ItemEnchant(enchants: 9);
        Dictionary<ItemTag, int> gradeCost = Cost(session);
        Assert.That(gradeCost, Is.Not.EqualTo(stagedCost), "the +9 cost differs from the +0 one");
        int onyx = Held(session, ItemTag.Onix);
        test.TakeSent();

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.False);
        Assert.Multiple(() => {
            Assert.That(item.Enchant!.Enchants, Is.EqualTo(9));
            Assert.That(item.Enchant.EnchantExp, Is.EqualTo(0));
            Assert.That(Held(session, ItemTag.Onix), Is.EqualTo(onyx), "nothing taken");
            Assert.That(test.TakeSent().Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.ItemEnchant }), "the new stage");
        });
        if (type == EnchantType.Ophelia) {
            Assert.That(session.ItemEnchant.OpheliaRate(), Is.EqualTo(40f), "the +9 rate (try for +10)");
        }

        Assert.That(session.ItemEnchant.Enchant(gear.Uid), Is.True);
        int peachy = Maple2.Server.Core.Formulas.Enchant.GetPeachyCost(item, 9).Single(cost => cost.Tag == ItemTag.Onix).Amount;
        Assert.That(onyx - Held(session, ItemTag.Onix), Is.EqualTo(type == EnchantType.Ophelia ? gradeCost[ItemTag.Onix] : peachy), "the +9 cost");
    }
}
