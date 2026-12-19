using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game;

// The options of an item whose client data names a constantID or randomID come from the client's own option tables
// (ClientItemOptionTable): the constant rank the client finds at the item's rarity and the random options it rolls,
// with nothing from the server pack's option tables added. Made-up ids; the data cites are in Ingest/ClientItemOptionsTests.
[NonParallelizable]
public class ItemClientOptionStatsTests {
    private const int MinWeaponAtk = 27, MaxWeaponAtk = 28, Strength = 0, Health = 4, Accuracy = 0x15;

    private TestGameSession test = null!;
    private ItemStatsCalculator calculator = null!;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        calculator = new ItemStatsCalculator { TableMetadata = test.TableMetadata };
    }

    private static ClientItemOptionTable.ConstantValue Stat(string name, int stat, int value, uint luaIndex = 0) =>
        new(name, stat, 0, value, luaIndex);

    private static Item Item(ItemMetadataClientOption? client, int rarity, ItemMetadataOption? serverOption = null) {
        ItemMetadata metadata = TestGameSession.Metadata(15200001, slot: EquipSlot.RH, type: 1, slotMax: 1);
        return new Item(metadata with { Option = serverOption, ClientOption = client }, rarity);
    }

    private void SetTable(Dictionary<int, ClientItemOptionTable.ConstantRank[]>? constants = null,
                          Dictionary<int, ClientItemOptionTable.RandomOption>? randoms = null,
                          Dictionary<int, ClientItemOptionTable.Variation>? variations = null) {
        test.SetTable(new ClientItemOptionTable(constants ?? new(), randoms ?? new(), variations ?? new()));
    }

    private static Dictionary<BasicAttribute, int> Basic(ItemStats.Option option) =>
        option.Basic.ToDictionary(entry => entry.Key, entry => entry.Value.Value);

    // The legendary staff's row: rank 5 of its constantID gives 5519~5839 at rarity 5 (and the rank below it at 4).
    [Test]
    public void Constant_TakesTheLastRankNotAboveTheRarity() {
        SetTable(new Dictionary<int, ClientItemOptionTable.ConstantRank[]> {
            [7001] = [
                new(0, false, [Stat("wapmin", MinWeaponAtk, 100), Stat("wapmax", MaxWeaponAtk, 110)]),
                new(5, false, [Stat("wapmin", MinWeaponAtk, 5519), Stat("wapmax", MaxWeaponAtk, 5839)]),
            ],
        });
        var client = new ItemMetadataClientOption(7001, 0, 1, 0, 0, false);

        ItemStats? stats = calculator.GetStats(Item(client, 5));
        Assert.That(stats, Is.Not.Null);
        Assert.That(Basic(stats![ItemStats.Type.Constant]), Is.EquivalentTo(new Dictionary<BasicAttribute, int> {
            [BasicAttribute.MinWeaponAtk] = 5519, [BasicAttribute.MaxWeaponAtk] = 5839,
        }));
        Assert.That(stats[ItemStats.Type.Random].Count, Is.Zero, "no randomID: no random option");
        Assert.That(stats[ItemStats.Type.Static].Count, Is.Zero, "nothing from the server pack's static options");
        Assert.That(Basic(calculator.GetStats(Item(client, 4))![ItemStats.Type.Constant])[BasicAttribute.MinWeaponAtk], Is.EqualTo(100));
    }

    // A createType 3 rank adds the item formula's value to a stat; a special ability takes its value; a stat whose
    // value is not above 0 is not set.
    [Test]
    public void Constant_FormulaRankAndSpecialAbilities() {
        SetTable(new Dictionary<int, ClientItemOptionTable.ConstantRank[]> {
            [7002] = [
                new(1, true, [
                    Stat("hit", Accuracy, 10, 1), Stat("str", Strength, 0),
                    new ClientItemOptionTable.ConstantValue("sgi", -1, 9, 5, 0),
                ]),
            ],
        });
        // Accuracy at level factor 50: round(1.6 * 50 + 75.4) = 155, plus the row's 10.
        ItemStats stats = calculator.GetStats(Item(new ItemMetadataClientOption(7002, 0, 1, 50, 0, false), 5))!;
        Assert.That(Basic(stats[ItemStats.Type.Constant]), Is.EquivalentTo(new Dictionary<BasicAttribute, int> {
            [BasicAttributeIds.ServerStat(Accuracy)] = 165,
        }));
        Assert.That(stats[ItemStats.Type.Constant].Special[(SpecialAttribute) 9].Value, Is.EqualTo(5));
    }

    // The random code's values roll their variation rows; with every value drawn the result does not hang on the
    // random numbers. The item command's roll-max takes each row's highest value.
    [Test]
    public void Random_RollsTheItemsRandomCode() {
        SetTable(
            constants: new Dictionary<int, ClientItemOptionTable.ConstantRank[]> { [7003] = [new(0, false, [Stat("hp", Health, 1)])] },
            randoms: new Dictionary<int, ClientItemOptionTable.RandomOption> {
                [8003] = new(2, false, 0, [
                    new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1),
                    new ClientItemOptionTable.RandomValue("hp", Health, 0, 2, 1),
                ]),
            },
            variations: new Dictionary<int, ClientItemOptionTable.Variation> {
                [1] = new(0, [new(7, 1)]),
                [2] = new(0, [new(3, 1), new(8, 1), new(50, 0)]),
            });
        var client = new ItemMetadataClientOption(7003, 8003, 1, 0, 0, false);

        ItemStats stats = calculator.GetStats(Item(client, 4))!;
        Dictionary<BasicAttribute, int> random = Basic(stats[ItemStats.Type.Random]);
        Assert.That(random.Keys, Is.EquivalentTo(new[] { BasicAttribute.Strength, BasicAttribute.Health }));
        Assert.That(random[BasicAttribute.Strength], Is.EqualTo(7));
        Assert.That(random[BasicAttribute.Health], Is.AnyOf(3, 8));

        ItemStats max = calculator.GetStats(Item(client, 4), rollMax: true)!;
        Assert.That(Basic(max[ItemStats.Type.Random])[BasicAttribute.Health], Is.EqualTo(8), "a weight 0 value is never rolled");
    }

    // A pet's random code comes from its rarity (0x3a2c941..944), not its randomID.
    [Test]
    public void Random_PetTakesTheRarityCode() {
        SetTable(
            constants: new Dictionary<int, ClientItemOptionTable.ConstantRank[]> { [7004] = [new(0, false, [Stat("hp", Health, 1)])] },
            randoms: new Dictionary<int, ClientItemOptionTable.RandomOption> {
                [0x3a2c943] = new(1, false, 0, [new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1)]),
                [8004] = new(1, false, 0, [new ClientItemOptionTable.RandomValue("hp", Health, 0, 1, 1)]),
            },
            variations: new Dictionary<int, ClientItemOptionTable.Variation> { [1] = new(0, [new(4, 1)]) });

        ItemStats stats = calculator.GetStats(Item(new ItemMetadataClientOption(7004, 8004, 1, 0, 0, true), 4))!;
        Assert.That(Basic(stats[ItemStats.Type.Random]), Is.EquivalentTo(new Dictionary<BasicAttribute, int> { [BasicAttribute.Strength] = 4 }));
    }

    private void SetChangeTable() {
        SetTable(
            constants: new Dictionary<int, ClientItemOptionTable.ConstantRank[]> { [7005] = [new(0, false, [Stat("hp", Health, 1)])] },
            randoms: new Dictionary<int, ClientItemOptionTable.RandomOption> {
                [8005] = new(2, false, 0, [
                    new ClientItemOptionTable.RandomValue("str", Strength, 0, 1, 1),
                    new ClientItemOptionTable.RandomValue("hp", Health, 0, 2, 1),
                    new ClientItemOptionTable.RandomValue("hit", Accuracy, 0, 3, 1),
                ]),
            },
            variations: new Dictionary<int, ClientItemOptionTable.Variation> {
                [1] = new(0, [new(7, 1)]),
                [2] = new(0, [new(30, 1)]),
                [3] = new(0, [new(5, 1)]),
            });
    }

    private static Item WithRandom(Item item, Dictionary<BasicAttribute, int> random) {
        item.Stats = new ItemStats();
        foreach ((BasicAttribute attribute, int value) in random) {
            item.Stats[ItemStats.Type.Random].Basic[attribute] = new BasicOption(value);
        }
        return item;
    }

    // Change attributes on a client item rolls its client code again: the locked option keeps its stat and value, the
    // other is drawn from the rest of the code; as many options as the item held.
    [Test]
    public void ChangeAttributes_RollsTheClientCodeKeepingLockedOptions() {
        SetChangeTable();
        var client = new ItemMetadataClientOption(7005, 8005, 1, 0, 0, false);
        for (int i = 0; i < 8; i++) {
            Item item = WithRandom(Item(client, 4), new Dictionary<BasicAttribute, int> { [BasicAttribute.Strength] = 99, [BasicAttribute.Health] = 30 });
            Assert.That(calculator.UpdateRandomOption(ref item, new LockOption(BasicAttribute.Strength, true)), Is.True);
            Dictionary<BasicAttribute, int> random = Basic(item.Stats![ItemStats.Type.Random]);
            Assert.That(random.Count, Is.EqualTo(2));
            Assert.That(random[BasicAttribute.Strength], Is.EqualTo(99), "the locked value is kept");
            Assert.That(random.ContainsKey(BasicAttribute.Health) ? random[BasicAttribute.Health] : random[BasicAttributeIds.ServerStat(Accuracy)],
                Is.AnyOf(30, 5));
        }
    }

    // The fixed change rolls each option's own variation row again; a locked value is kept.
    [Test]
    public void FixedChangeAttributes_RollsEachValueFromItsClientRow() {
        SetChangeTable();
        Item item = WithRandom(Item(new ItemMetadataClientOption(7005, 8005, 1, 0, 0, false), 4),
            new Dictionary<BasicAttribute, int> { [BasicAttribute.Strength] = 1, [BasicAttribute.Health] = 2 });
        Assert.That(calculator.UpdateFixedOption(ref item, new LockOption(BasicAttribute.Health, true)), Is.True);
        Assert.That(Basic(item.Stats![ItemStats.Type.Random]), Is.EquivalentTo(new Dictionary<BasicAttribute, int> {
            [BasicAttribute.Strength] = 7, [BasicAttribute.Health] = 2,
        }));
    }

    // Without client option tables (the GMS2 profile) or client option ids the server pack's options are used: an
    // item without server options has none.
    [Test]
    public void WithoutClientTablesOrIds_TheServerPackOptionsAreUsed() {
        var client = new ItemMetadataClientOption(7001, 0, 1, 0, 0, false);
        Assert.That(calculator.GetStats(Item(client, 5)), Is.Null, "empty client tables");
        SetTable(new Dictionary<int, ClientItemOptionTable.ConstantRank[]> { [7001] = [new(0, false, [Stat("str", Strength, 3)])] });
        Assert.That(calculator.GetStats(Item(null, 5)), Is.Null, "no client option ids");
    }
}
