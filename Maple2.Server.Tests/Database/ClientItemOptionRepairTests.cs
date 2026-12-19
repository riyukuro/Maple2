using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// An item stored while its options came from the server pack's option tables gets the client's when it loads
// (ClientItemStats.Repair, GameStorage.ToItem): its constant options set to the client's rank, its static options
// removed, and its random options rolled again from its client code unless the client's roll could have given them.
// The repaired item is written at its next save. Made-up ids; the in-memory store (no MySQL).
[NonParallelizable]
public class ClientItemOptionRepairTests {
    private const int ItemId = 15200001, Constant = 7001, Random = 8001, RandomOfThree = 8002;
    private const int PetItem = 61000099, PetConstant = 7002, PetCode = 0x3a2c941;
    private const int Gem = 40200201;
    private const int Strength = 0, Dexterity = 1, Health = 4;
    // The client's special ability id of wapRate (the weapon attack gemstones), the server's GearDropRate.
    private const SpecialAttribute WapRate = (SpecialAttribute) 6;

    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private static ClientItemOptionTable Table() => new(
        new Dictionary<int, ClientItemOptionTable.ConstantRank[]> {
            [Constant] = [new(0, false, [new ClientItemOptionTable.ConstantValue("wapmin", 27, 0, 5519, 0)])],
            [PetConstant] = [new(0, false, [new ClientItemOptionTable.ConstantValue("hp", Health, 0, 50, 0)])],
            [Gem] = [new(0, false, [new ClientItemOptionTable.ConstantValue("wapRate", -1, (int) WapRate, 5, 0)])],
        },
        new Dictionary<int, ClientItemOptionTable.RandomOption> {
            [Random] = new(2, false, 0, [
                new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1),
                new ClientItemOptionTable.RandomValue("hp", Health, 0, 2, 1),
            ]),
            [RandomOfThree] = new(2, false, 0, [
                new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1),
                new ClientItemOptionTable.RandomValue("dex", Dexterity, 0, 3, 1),
                new ClientItemOptionTable.RandomValue("hp", Health, 0, 2, 1),
            ]),
            [PetCode] = new(1, false, 0, [new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1)]),
        },
        new Dictionary<int, ClientItemOptionTable.Variation> {
            [1] = new(0, [new(7, 1), new(9, 1)]),
            [2] = new(0, [new(30, 1), new(40, 0)]),
            [3] = new(0, [new(11, 1), new(13, 1)]),
        });

    private static ItemMetadata Metadata(int randomId = Random) =>
        TestGameSession.Metadata(ItemId, slot: EquipSlot.RH, type: 1, slotMax: 1) with {
            ClientOption = new ItemMetadataClientOption(Constant, randomId, 1, 0, 0, false),
        };

    // A row as the server pack's tables made it: constant 1237, a static option, the given random options.
    private Item StoreServerMade(ItemMetadata metadata, Dictionary<BasicAttribute, int> random) {
        test.Register(metadata);
        var stats = new ItemStats();
        stats[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(1237);
        stats[ItemStats.Type.Static].Basic[BasicAttribute.Dexterity] = new BasicOption(12);
        foreach ((BasicAttribute attribute, int value) in random) {
            stats[ItemStats.Type.Random].Basic[attribute] = new BasicOption(value);
        }
        using GameStorage.Request db = test.Storage.Context();
        return db.CreateItem(test.CharacterId, new Item(metadata, 4) { Stats = stats }) ?? throw new System.InvalidOperationException("item row not created");
    }

    private Item Load(long uid) {
        using GameStorage.Request db = test.Storage.Context();
        return db.GetItem(uid) ?? throw new System.InvalidOperationException("item not loaded");
    }

    private static Dictionary<BasicAttribute, int> Basic(ItemStats stats, ItemStats.Type type) =>
        stats[type].Basic.ToDictionary(entry => entry.Key, entry => entry.Value.Value);

    private static Dictionary<SpecialAttribute, int> Special(ItemStats stats, ItemStats.Type type) =>
        stats[type].Special.ToDictionary(entry => entry.Key, entry => entry.Value.Value);

    private static Func<uint> Draws(uint seed) {
        uint state = seed;
        return () => state = unchecked(state * 1664525u + 1013904223u);
    }

    // The server-made options of an item stored before the client tables (made while the table was empty, as an
    // ingest without them leaves it) are replaced at load; a second load gives the same options, and once saved the
    // row holds them.
    [Test]
    public void ServerMadeOptions_TakeTheClientsAtLoad() {
        Item stored = StoreServerMade(Metadata(), new Dictionary<BasicAttribute, int> { [BasicAttribute.Defense] = 500 });
        Assume.That(Basic(stored.Stats!, ItemStats.Type.Constant)[BasicAttribute.MinWeaponAtk], Is.EqualTo(1237), "empty table: stored as made");
        test.SetTable(Table());

        Item loaded = Load(stored.Uid);
        Assert.That(Basic(loaded.Stats!, ItemStats.Type.Constant), Is.EquivalentTo(new Dictionary<BasicAttribute, int> { [BasicAttribute.MinWeaponAtk] = 5519 }));
        Assert.That(loaded.Stats![ItemStats.Type.Static].Count, Is.Zero, "no static options in the client's tables");
        Dictionary<BasicAttribute, int> random = Basic(loaded.Stats, ItemStats.Type.Random);
        Assert.That(random.Keys, Is.EquivalentTo(new[] { BasicAttribute.Strength, BasicAttribute.Health }));
        Assert.That(random[BasicAttribute.Strength], Is.AnyOf(7, 9));
        Assert.That(random[BasicAttribute.Health], Is.EqualTo(30), "a weight 0 value is never rolled");
        Assert.That(Basic(Load(stored.Uid).Stats!, ItemStats.Type.Random), Is.EquivalentTo(random), "the same roll before a save");

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveItems(test.CharacterId, [loaded], []), Is.True);
        }
        test.SetTable(ClientItemOptionTable.Empty);
        ItemStats saved = Load(stored.Uid).Stats!;
        Assert.Multiple(() => {
            Assert.That(Basic(saved, ItemStats.Type.Constant)[BasicAttribute.MinWeaponAtk], Is.EqualTo(5519), "the repaired item is written at its save");
            Assert.That(saved[ItemStats.Type.Static].Count, Is.Zero);
            Assert.That(Basic(saved, ItemStats.Type.Random), Is.EquivalentTo(random));
        });
    }

    // Random options the client's roll of the code could have given are kept as they are. The code picks 2 of 3 names,
    // so at most one of these pairs is the item's seeded roll: a repair that rolled them again would fail the others.
    [TestCase(BasicAttribute.Strength, 7, BasicAttribute.Health, 30)]
    [TestCase(BasicAttribute.Strength, 9, BasicAttribute.Dexterity, 11)]
    [TestCase(BasicAttribute.Dexterity, 13, BasicAttribute.Health, 30)]
    public void RandomOptionsTheClientCouldRoll_AreKept(BasicAttribute first, int firstValue, BasicAttribute second, int secondValue) {
        var pair = new Dictionary<BasicAttribute, int> { [first] = firstValue, [second] = secondValue };
        Item stored = StoreServerMade(Metadata(RandomOfThree), pair);
        test.SetTable(Table());
        Assert.That(Basic(Load(stored.Uid).Stats!, ItemStats.Type.Random), Is.EquivalentTo(pair));
    }

    // A value its variation row does not roll (weight 0, or not in the row) is rolled again.
    [TestCase(40)]
    [TestCase(31)]
    public void AValueTheRowDoesNotRoll_IsRolledAgain(int health) {
        Item stored = StoreServerMade(Metadata(), new Dictionary<BasicAttribute, int> { [BasicAttribute.Strength] = 9, [BasicAttribute.Health] = health });
        test.SetTable(Table());
        Assert.That(Basic(Load(stored.Uid).Stats!, ItemStats.Type.Random)[BasicAttribute.Health], Is.EqualTo(30));
    }

    // An item without a client random code has no random options.
    [Test]
    public void NoRandomCode_ClearsTheRandomOptions() {
        Item stored = StoreServerMade(Metadata(randomId: 0), new Dictionary<BasicAttribute, int> { [BasicAttribute.Defense] = 500 });
        test.SetTable(Table());
        Assert.That(Load(stored.Uid).Stats![ItemStats.Type.Random].Count, Is.Zero);
    }

    // Without client option tables (the GMS2 profile) or client option ids nothing changes.
    [Test]
    public void WithoutClientTablesOrIds_NothingChanges() {
        Item stored = StoreServerMade(Metadata(), new Dictionary<BasicAttribute, int> { [BasicAttribute.Defense] = 500 });
        ItemStats loaded = Load(stored.Uid).Stats!;
        Assert.That(Basic(loaded, ItemStats.Type.Constant)[BasicAttribute.MinWeaponAtk], Is.EqualTo(1237));
        Assert.That(loaded[ItemStats.Type.Static].Count, Is.EqualTo(1));

        test.SetTable(Table());
        Item plain = StoreServerMade(Metadata() with { ClientOption = null }, new Dictionary<BasicAttribute, int> { [BasicAttribute.Defense] = 500 });
        Assert.That(Basic(Load(plain.Uid).Stats!, ItemStats.Type.Random), Is.EquivalentTo(new Dictionary<BasicAttribute, int> { [BasicAttribute.Defense] = 500 }));
    }

    // Repair writes only the option groups it owns: the title and empowerment groups, the enchant, the limit break and
    // the socketed gems (RepairSockets repairs those) are left as they are, and a second repair changes nothing.
    [Test]
    public void Repair_LeavesTheOtherGroupsAndRunsOnce() {
        ClientItemOptionTable table = Table();
        var gemStats = new ItemStats();
        gemStats[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(3);
        var stats = new ItemStats();
        stats[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(1237);
        stats[ItemStats.Type.Static].Basic[BasicAttribute.Dexterity] = new BasicOption(12);
        stats[ItemStats.Type.Random].Basic[BasicAttribute.Defense] = new BasicOption(500);
        stats[ItemStats.Type.Title].Basic[BasicAttribute.Health] = new BasicOption(100);
        stats[ItemStats.Type.Empowerment].Special[SpecialAttribute.BossNpcDamage] = new SpecialOption(20);
        var enchant = new ItemEnchant(5, 10, basicOptions: new Dictionary<BasicAttribute, BasicOption> { [BasicAttribute.MinWeaponAtk] = new BasicOption(40) });
        var limitBreak = new ItemLimitBreak(3, new Dictionary<BasicAttribute, BasicOption> { [BasicAttribute.Strength] = new BasicOption(6) },
            new Dictionary<SpecialAttribute, SpecialOption> { [SpecialAttribute.TotalDamage] = new SpecialOption(7) });
        var socket = new ItemSocket(3, [new ItemGemstone(Gem, stats: gemStats), null]);
        var item = new Item(Metadata(), 4) { Uid = 7_000_001, Stats = stats, Enchant = enchant, LimitBreak = limitBreak, Socket = socket };

        Assert.That(ClientItemStats.Repair(table, item), Is.True);
        Dictionary<BasicAttribute, int> random = Basic(item.Stats!, ItemStats.Type.Random);
        Assert.That(ClientItemStats.Repair(table, item), Is.False, "a repaired item is left as it is");
        Assert.Multiple(() => {
            Assert.That(Basic(item.Stats!, ItemStats.Type.Random), Is.EquivalentTo(random));
            Assert.That(Basic(item.Stats!, ItemStats.Type.Title), Is.EquivalentTo(new Dictionary<BasicAttribute, int> { [BasicAttribute.Health] = 100 }));
            Assert.That(Special(item.Stats!, ItemStats.Type.Empowerment), Is.EquivalentTo(new Dictionary<SpecialAttribute, int> { [SpecialAttribute.BossNpcDamage] = 20 }));
            Assert.That(item.Enchant, Is.SameAs(enchant));
            Assert.That((enchant.Enchants, enchant.BasicOptions[BasicAttribute.MinWeaponAtk].Value), Is.EqualTo((5, 40)));
            Assert.That(item.LimitBreak, Is.SameAs(limitBreak));
            Assert.That((limitBreak.Level, limitBreak.BasicOptions[BasicAttribute.Strength].Value, limitBreak.SpecialOptions[SpecialAttribute.TotalDamage].Value), Is.EqualTo((3, 6, 7)));
            Assert.That(item.Socket, Is.SameAs(socket));
            Assert.That(socket.Sockets[0]!.Stats, Is.SameAs(gemStats));
            Assert.That(Basic(gemStats, ItemStats.Type.Constant), Is.EquivalentTo(new Dictionary<BasicAttribute, int> { [BasicAttribute.MinWeaponAtk] = 3 }));
            Assert.That(socket.Sockets[1], Is.Null);
        });
    }

    // A pet's random code goes by its rarity (none at rarity 1, 0x3a2c941 at rarity 2). A rarity 1 pet evolved to
    // rarity 2 takes the option its new code rolled (PetEvolveRules.EvolvedStats), so the load repair leaves it.
    [Test]
    public void APetEvolvedFromRarity1_IsLeftByRepair() {
        ClientItemOptionTable table = Table();
        ItemMetadata metadata = TestGameSession.Metadata(PetItem, type: 11, slotMax: 1) with {
            ClientOption = new ItemMetadataClientOption(PetConstant, 0, 1, 0, 0, true),
        };
        var pet = new Item(metadata, 1) { Uid = 7_000_002 };
        Func<uint> next = Draws(1);
        pet.Stats = ClientItemStats.Create(table, pet, false, next);
        Assume.That(pet.Stats![ItemStats.Type.Random].Count, Is.Zero, "no random code at rarity 1");
        Assert.That(ClientItemStats.Repair(table, pet), Is.False);

        pet.Rarity = 2;
        pet.Stats = PetEvolveRules.EvolvedStats(ClientItemStats.Create(table, pet, false, next), pet.Stats);
        Dictionary<BasicAttribute, int> random = Basic(pet.Stats!, ItemStats.Type.Random);
        Assert.That(random.Keys, Is.EquivalentTo(new[] { BasicAttribute.Strength }), "the new code picks one");
        Assert.That(ClientItemStats.Repair(table, pet), Is.False, "the evolved pet is left as it is");
        Assert.That(ClientItemStats.Repair(table, pet), Is.False);
        Assert.That(Basic(pet.Stats!, ItemStats.Type.Random), Is.EquivalentTo(random));
    }

    // A weapon attack gemstone takes its client constant row: the client's special ability id 6 (wapRate) at 5, as the
    // client reads it on the wire. One stored with the server pack's options gets the same at load, once.
    [Test]
    public void AWeaponAttackGem_HoldsTheClientsWapRate() {
        ClientItemOptionTable table = Table();
        ItemMetadata metadata = TestGameSession.Metadata(Gem, type: 13, slotMax: 1) with {
            ClientOption = new ItemMetadataClientOption(Gem, 0, 1, 0, 0, false),
        };
        var expected = new Dictionary<SpecialAttribute, int> { [WapRate] = 5 };
        ItemStats created = ClientItemStats.Create(table, new Item(metadata, 1) { Uid = 7_000_003 }, false, Draws(2))!;
        Assert.That(Special(created, ItemStats.Type.Constant), Is.EquivalentTo(expected));
        Assert.That(created[ItemStats.Type.Constant].Basic, Is.Empty);

        var serverMade = new ItemStats();
        serverMade[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(5);
        var gem = new Item(metadata, 1) { Uid = 7_000_004, Stats = serverMade };
        Assert.That(ClientItemStats.Repair(table, gem), Is.True);
        Assert.That(Special(gem.Stats!, ItemStats.Type.Constant), Is.EquivalentTo(expected));
        Assert.That(gem.Stats![ItemStats.Type.Constant].Basic, Is.Empty);
        Assert.That(ClientItemStats.Repair(table, gem), Is.False);
    }

    private static ItemMetadata GemMetadata() => TestGameSession.Metadata(Gem, type: 13, slotMax: 1) with {
        ClientOption = new ItemMetadataClientOption(Gem, 0, 1, 0, 0, false),
    };

    // The options of a weapon attack gem socketed now: socketing copies the bag gem's options (ItemSocketHandler).
    private static ItemStats FreshlySocketed(ClientItemOptionTable table) =>
        ClientItemStats.Create(table, new Item(GemMetadata(), Maple2.Model.Metadata.Constant.GemstoneGrade) { Uid = 7_000_005 }, false, Draws(3))!.Clone();

    // The server pack's options of the weapon attack gem: its weapon attack as a flat 5.
    private static ItemStats ServerMadeGem() {
        var stats = new ItemStats();
        stats[ItemStats.Type.Constant].Basic[BasicAttribute.MinWeaponAtk] = new BasicOption(5);
        stats[ItemStats.Type.Constant].Basic[BasicAttribute.MaxWeaponAtk] = new BasicOption(5);
        return stats;
    }

    // A weapon attack gem socketed while its options came from the server pack holds the same options as one socketed
    // now once repaired, so two copies of the gem add the same; a second repair, and a repair of a gem socketed now,
    // change nothing. A gem whose data names no client option row keeps its own.
    [Test]
    public void AnOldSocketedGem_HoldsWhatAFreshlySocketedOneHolds() {
        ClientItemOptionTable table = Table();
        ItemMetadata gemMetadata = GemMetadata();
        ItemMetadata serverGem = gemMetadata with { Id = Gem + 1, ClientOption = null };
        ItemMetadata? Lookup(int id) => id == Gem ? gemMetadata : id == serverGem.Id ? serverGem : null;
        ItemStats fresh = FreshlySocketed(table);
        Assume.That(Special(fresh, ItemStats.Type.Constant), Is.EquivalentTo(new Dictionary<SpecialAttribute, int> { [WapRate] = 5 }));

        ItemStats serverGemStats = ServerMadeGem();
        var socket = new ItemSocket(3, [new ItemGemstone(Gem, stats: ServerMadeGem()), new ItemGemstone(serverGem.Id, stats: serverGemStats), null]);
        var item = new Item(Metadata() with { ClientOption = null }, 4) { Uid = 7_000_006, Socket = socket };

        Assert.That(ClientItemStats.RepairSockets(table, item, Lookup), Is.True);
        ItemStats repaired = socket.Sockets[0]!.Stats!;
        Assert.Multiple(() => {
            Assert.That(Special(repaired, ItemStats.Type.Constant), Is.EquivalentTo(Special(fresh, ItemStats.Type.Constant)));
            Assert.That(Basic(repaired, ItemStats.Type.Constant), Is.EquivalentTo(Basic(fresh, ItemStats.Type.Constant)), "no flat weapon attack");
            Assert.That(Basic(repaired, ItemStats.Type.Random), Is.EquivalentTo(Basic(fresh, ItemStats.Type.Random)));
            Assert.That(repaired[ItemStats.Type.Static].Count, Is.EqualTo(fresh[ItemStats.Type.Static].Count));
            Assert.That(socket.Sockets[1]!.Stats, Is.SameAs(serverGemStats), "a gem without a client row is left");
            Assert.That(Basic(serverGemStats, ItemStats.Type.Constant)[BasicAttribute.MinWeaponAtk], Is.EqualTo(5));
        });
        Assert.That(ClientItemStats.RepairSockets(table, item, Lookup), Is.False, "a repaired gem is left as it is");

        var now = new Item(Metadata(), 4) { Uid = 7_000_007, Socket = new ItemSocket(1, [new ItemGemstone(Gem, stats: fresh)]) };
        Assert.That(ClientItemStats.RepairSockets(table, now, Lookup), Is.False, "a gem socketed now is left as it is");
        Assert.That(ClientItemStats.RepairSockets(ClientItemOptionTable.Empty, new Item(Metadata(), 4) {
            Socket = new ItemSocket(1, [new ItemGemstone(Gem, stats: ServerMadeGem())]),
        }, Lookup), Is.False, "nothing without the client's tables");
    }

    // The load repairs the socketed gems of a stored item, and the item's save writes them.
    [Test]
    public void AStoredItemsOldSocketedGem_IsRepairedAtLoad() {
        test.Register(GemMetadata());
        Item stored = StoreServerMade(Metadata(), new Dictionary<BasicAttribute, int>());
        stored.Socket = new ItemSocket(1, [new ItemGemstone(Gem, stats: ServerMadeGem())]);
        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveItems(test.CharacterId, [stored], []), Is.True);
        }
        Assume.That(Basic(Load(stored.Uid).Socket!.Sockets[0]!.Stats!, ItemStats.Type.Constant), Contains.Key(BasicAttribute.MinWeaponAtk), "empty table: stored as socketed");

        test.SetTable(Table());
        ItemStats fresh = FreshlySocketed(Table());
        Item loaded = Load(stored.Uid);
        ItemStats gem = loaded.Socket!.Sockets[0]!.Stats!;
        Assert.That(Special(gem, ItemStats.Type.Constant), Is.EquivalentTo(Special(fresh, ItemStats.Type.Constant)));
        Assert.That(gem[ItemStats.Type.Constant].Basic, Is.Empty);

        using (GameStorage.Request db = test.Storage.Context()) {
            Assert.That(db.SaveItems(test.CharacterId, [loaded], []), Is.True);
        }
        test.SetTable(ClientItemOptionTable.Empty);
        Assert.That(Special(Load(stored.Uid).Socket!.Sockets[0]!.Stats!, ItemStats.Type.Constant), Is.EquivalentTo(Special(fresh, ItemStats.Type.Constant)),
            "the repaired gem is written at the item's save");
    }
}
