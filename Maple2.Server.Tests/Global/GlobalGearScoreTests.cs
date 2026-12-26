using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Global;

// The gear score of the global client: the numbers are those of the script the client itself runs (calcItemLevel,
// calcOHItemAdditionalLevel, calcUnlimitedEnchantItemLevel) and of its character window.
public class GlobalGearScoreTests {
    [TestCase(60, 4, 52, 15, 9385)] // Gaap's Demonwing Staff +15: 3128 and 6257
    [TestCase(60, 4, 16, 15, 562)] // Wizard's Demonwing Vambraces +15: 187 and 375
    [TestCase(60, 4, 13, 15, 1971)] // the circlet of the set: 657 and 1314
    [TestCase(49, 6, 32, 3, 551)] // below gear score 50: 515 and 36
    [TestCase(70, 3, 51, 10, 1022)] // rarity 3: 710 and 312
    [TestCase(80, 5, 22, 0, 36714)]
    [TestCase(65, 5, 32, 0, 2472)] // no level factor
    [TestCase(60, 4, 2, 15, 0)] // no share for the subtype: the script fails
    [TestCase(0, 4, 52, 15, 0)]
    public void ItemLevel_IsTheScripts(int gearScore, int rarity, int subType, int enchants, int expected) {
        Assert.That(GlobalGearScore.ItemLevel(gearScore, rarity, subType, enchants, 0), Is.EqualTo(expected));
    }

    [Test]
    public void ItemLevel_AddsTheLimitBreak() {
        Assert.That(GlobalGearScore.ItemLevel(60, 4, 52, 15, 1), Is.EqualTo(9385 + 85138));
    }

    [TestCase(0, 1000, 500)]
    [TestCase(100, 1000, 500)]
    [TestCase(1000, 700, 910)]
    [TestCase(899, 1000, 989)]
    [TestCase(900, 1000, 1000)]
    [TestCase(1000, 1000, 1000)]
    [TestCase(1000, 3000, 1666)]
    [TestCase(0, 0, 0)]
    public void PairLevel_IsTheScripts(int first, int second, int expected) {
        Assert.That(GlobalGearScore.PairLevel(first, second), Is.EqualTo(expected));
    }

    [Test]
    public void Total_IsTheCharacterWindows() {
        Assert.Multiple(() => {
            // The staff and the vambraces above, worn: the window shows 9947.
            Assert.That(GlobalGearScore.Total([new(1, false, 9385), new(0, false, 562)]), Is.EqualTo(9947));
            // One dagger counts half, in either hand; two are a pair.
            Assert.That(GlobalGearScore.Total([new(1, true, 1000)]), Is.EqualTo(500));
            Assert.That(GlobalGearScore.Total([new(2, true, 1000)]), Is.EqualTo(500));
            Assert.That(GlobalGearScore.Total([new(1, true, 1000), new(2, true, 700)]), Is.EqualTo(910));
            // A shield adds nothing.
            Assert.That(GlobalGearScore.Total([new(1, false, 1000), new(2, false, 5000)]), Is.EqualTo(1000));
            Assert.That(GlobalGearScore.Total([]), Is.Zero);
        });
    }
}
