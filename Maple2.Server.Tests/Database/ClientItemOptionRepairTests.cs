using System.Collections.Generic;
using System.Linq;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Database;

// An item stored while its options came from the server pack's option tables gets the client's when it loads
// (ClientItemStats.Repair, GameStorage.ToItem): its constant options set to the client's rank, its static options
// removed, and its random options rolled again from its client code unless the client's roll could have given them.
// The repaired item is written at its next save. Made-up ids; the in-memory store (no MySQL).
[NonParallelizable]
public class ClientItemOptionRepairTests {
    private const int ItemId = 15200001, Constant = 7001, Random = 8001;
    private const int Strength = 0, Health = 4;

    private TestGameSession test = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
    }

    private static ClientItemOptionTable Table() => new(
        new Dictionary<int, ClientItemOptionTable.ConstantRank[]> {
            [Constant] = [new(0, false, [new ClientItemOptionTable.ConstantValue("wapmin", 27, 0, 5519, 0)])],
        },
        new Dictionary<int, ClientItemOptionTable.RandomOption> {
            [Random] = new(2, false, 0, [
                new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1),
                new ClientItemOptionTable.RandomValue("hp", Health, 0, 2, 1),
            ]),
        },
        new Dictionary<int, ClientItemOptionTable.Variation> {
            [1] = new(0, [new(7, 1), new(9, 1)]),
            [2] = new(0, [new(30, 1), new(40, 0)]),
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

    // Random options the client's roll of the code could have given are kept as they are.
    [Test]
    public void RandomOptionsTheClientCouldRoll_AreKept() {
        Item stored = StoreServerMade(Metadata(), new Dictionary<BasicAttribute, int> { [BasicAttribute.Strength] = 9, [BasicAttribute.Health] = 30 });
        test.SetTable(Table());
        Assert.That(Basic(Load(stored.Uid).Stats!, ItemStats.Type.Random), Is.EquivalentTo(new Dictionary<BasicAttribute, int> {
            [BasicAttribute.Strength] = 9, [BasicAttribute.Health] = 30,
        }));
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
}
