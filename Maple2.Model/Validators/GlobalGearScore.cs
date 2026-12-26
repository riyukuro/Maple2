namespace Maple2.Model.Validators;

// The gear score as the global client computes it for its own character window; GearScoreRules is KMS2's, which gives
// other numbers for the same gear (636 where the global client's window has 9947). The item level is the client script's
// calcItemLevel (CItem::UpdateItemLevel, commonfiles/item.cpp), the sum over the worn gear is PC::vfunc_126
// (client/ms2/pc.cpp, the part under MS2_GMS2).
public static class GlobalGearScore {
    // One worn item for the sum. Hand: 0 any slot but the hands, 1 the right hand, 2 the left hand. OneHand: the first
    // slot of the item's data is OH, as the daggers' and throwing stars' is.
    public readonly record struct Worn(int Hand, bool OneHand, int Level);

    // calcItemLevel in the global region, and calcUnlimitedEnchantItemLevel, which is the same in both clients. The item's
    // own rarity counts, not its data's rank. The script also takes the item's level limit, which changes nothing in this
    // region, and fails for a subtype without a share (hair, face and the like): the level stays 0.
    public static int ItemLevel(int gearScore, int rarity, int subType, int enchants, int limitBreakLevel) {
        return ScriptLevel(gearScore, rarity, subType, enchants) + GearScoreRules.LimitBreakLevel(limitBreakLevel);
    }

    private static int ScriptLevel(int gearScore, int rarity, int subType, int enchants) {
        if (gearScore <= 0 || rarity is < 1 or > 6 || subType is not (>= 12 and <= 22 or >= 30 and <= 34 or 40 or 41 or >= 50 and <= 56)) {
            return 0;
        }

        double level = 10.0 * gearScore + 5.0 * (rarity - 1);
        if (rarity > 3 && gearScore >= 50) {
            if (gearScore > 99) {
                return 0; // the script's table ends there
            }
            level = (2.0 + LevelFactor(gearScore)) * 1030.0 * RarityFactor(rarity);
        }
        level *= GearScoreRules.TypeFactor(subType);
        // The client takes both results as whole numbers.
        return (int) level + (int) (level * EnchantRate(rarity, Math.Clamp(enchants, 0, 15)));
    }

    // levelScoreFactorNA.
    private static double LevelFactor(int gearScore) {
        return gearScore switch {
            57 => 2.899,
            60 => 3.4442,
            67 => 12.538,
            70 => 14.15,
            80 => 45.91,
            90 => 140.13,
            _ => 0.0,
        };
    }

    // rankScoreFactor.
    private static double RarityFactor(int rarity) {
        return rarity switch {
            4 => 0.558,
            5 => 1.2,
            _ => 1.9,
        };
    }

    // The enchant's part of the level: one table for rarity 1 to 3, one from 4.
    private static double EnchantRate(int rarity, int enchants) {
        ReadOnlySpan<double> low = [0, 0.02, 0.04, 0.06, 0.08, 0.1, 0.14, 0.18, 0.23, 0.29, 0.44, 0.74, 1.05, 1.36, 1.68, 2];
        ReadOnlySpan<double> high = [0, 0.02, 0.04, 0.07, 0.1, 0.14, 0.19, 0.25, 0.32, 0.4, 0.5, 0.64, 0.84, 1.12, 1.5, 2];
        return rarity > 3 ? high[enchants] : low[enchants];
    }

    // The client script's calcOHItemAdditionalLevel: from 90% of the higher level the higher one, below that the lower
    // one and its part of the difference, but never less than half of the higher one.
    public static int PairLevel(int first, int second) {
        double low = Math.Min(first, second);
        double high = Math.Max(first, second);
        if (high <= 0) {
            return 0;
        }
        return (int) (low / high >= 0.9 ? high : Math.Max(high / 2, low + low * (high - low) / high));
    }

    // The left hand's item counts only beside or in place of a one-hand weapon; one such weapon alone counts half.
    public static int Total(IEnumerable<Worn> worn) {
        long total = 0;
        Worn right = default;
        Worn left = default;
        foreach (Worn item in worn) {
            switch (item.Hand) {
                case 1:
                    right = item;
                    break;
                case 2:
                    left = item;
                    break;
                default:
                    total += item.Level;
                    break;
            }
        }

        // The feature OHItemAdditionalLevel01 is on in the global client.
        total += right.OneHand || left.OneHand && right.Level == 0
            ? PairLevel(left.OneHand ? left.Level : 0, right.Level)
            : right.Level;
        return (int) Math.Min(total, int.MaxValue);
    }
}
