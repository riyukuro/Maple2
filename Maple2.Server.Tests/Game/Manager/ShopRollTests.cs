using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Model.Game.Shop;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Manager;

// The products a shop with a reset draws, and how a long list is sent.
public class ShopRollTests {
    private const int ShopId = 109;
    private const int ItemId = 20000002;

    private static readonly ShopItemMetadata.Requirement NoRequirement = new(0, new ShopItemMetadata.Achievement(0, 0),
        new ShopItemMetadata.Championship(0, 0), new ShopItemMetadata.GuildNpc(default, 0), new ShopItemMetadata.QuestAlliance(default, 0));

    private static ShopItemMetadata Row(int id, long weight) => new(id, ShopId, ItemId, 1, new ShopCost { Type = ShopCurrencyType.Meso, Amount = 20 },
        5, "", NoRequirement, null, 1, default, "", false, false, weight, false);

    // Opens the shop and gives the product rows each product packet counts, and the total the shop names.
    private static List<int> Open(IEnumerable<ShopItemMetadata> rows, bool reset, int min, int max) {
        var test = new TestGameSession();
        test.SetServerTable(new ShopTable(new Dictionary<int, ShopMetadata> {
            [ShopId] = new(ShopId, 0, "shop", ShopFrameType.Default, false, false, false, false, false, false, false, 0, reset,
                new ShopRestockData(ResetType.Day, ShopCurrencyType.Meso, ShopCurrencyType.Meso, min, max, 1000, false, true, false)),
        }));
        test.SetServerTable(new ShopItemTable(new Dictionary<int, Dictionary<int, ShopItemMetadata>> { [ShopId] = rows.ToDictionary(row => row.Id) }));
        test.Register(TestGameSession.Metadata(ItemId));
        using GameSession session = test.Start();
        test.TakeSent();
        session.Shop.Load(ShopId);
        Assert.That(test.Errors, Is.Empty);
        // Shop 1 is the product list: the opcode, the command, the count of its rows.
        return test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.Shop && packet[2] == 1).Select(packet => (int) packet[3]).ToList();
    }

    [Test]
    public void ARowOfWeight0_IsNeverDrawn() {
        for (int i = 0; i < 200; i++) {
            ShopItemMetadata[] drawn = ShopRules.RollOrder([Row(1, 0), Row(2, 1), Row(3, 10000)], new Random(i)).ToArray();
            Assert.That(drawn.Select(row => row.Id), Is.EquivalentTo(new[] { 2, 3 }));
        }
    }

    // The place in the list does not count: rows of one weight come first equally often, and one of twice the weight
    // twice as often as each of them.
    [Test]
    public void TheDraw_GoesByWeightAndNotByPlace() {
        ShopItemMetadata[] rows = [Row(1, 30), Row(2, 30), Row(3, 60), Row(4, 30)];
        var random = new Random(1);
        const int rolls = 50000;
        Dictionary<int, int> first = rows.ToDictionary(row => row.Id, _ => 0);
        for (int i = 0; i < rolls; i++) {
            first[ShopRules.RollOrder(rows, random).First().Id]++;
        }

        Assert.Multiple(() => {
            Assert.That(first[1] / (double) rolls, Is.EqualTo(0.2).Within(0.01));
            Assert.That(first[2] / (double) rolls, Is.EqualTo(0.2).Within(0.01));
            Assert.That(first[3] / (double) rolls, Is.EqualTo(0.4).Within(0.01));
            Assert.That(first[4] / (double) rolls, Is.EqualTo(0.2).Within(0.01));
        });
    }

    [Test]
    public void TheCount_IsBetweenMinAndMax() {
        var random = new Random(1);
        Assert.That(ShopRules.RollCount(12, 12, random), Is.EqualTo(12));
        Assert.That(Enumerable.Range(0, 200).Select(_ => ShopRules.RollCount(2, 4, random)).Distinct(), Is.EquivalentTo(new[] { 2, 3, 4 }));
    }

    // Small weights are shares, not odds of being offered: the shop still shows its count of products.
    [Test]
    public void AShopOfSmallWeights_ShowsItsCount() {
        Assert.That(Open(Enumerable.Range(1, 400).Select(id => Row(id, 1)), true, 12, 12), Is.EqualTo(new[] { 12 }));
    }

    [Test]
    public void AShopWithMoreToShowThanItHas_ShowsAllThatCanBeDrawn() {
        Assert.That(Open([Row(1, 1000), Row(2, 1000), Row(3, 0)], true, 100, 100), Is.EqualTo(new[] { 2 }));
    }

    // The count is one byte: 300 rows in one packet were announced as 44.
    [Test]
    public void AListLongerThanAByteCounts_GoesInSeveralPackets() {
        Assert.That(Open(Enumerable.Range(1, 300).Select(id => Row(id, 10000)), false, 0, 0), Is.EqualTo(new[] { 255, 45 }));
        Assert.That(Open([], false, 0, 0), Is.EqualTo(new[] { 0 }));
    }
}
