namespace Ms2.Formats.Tables;

/// <summary>
/// Formula-computed constant option values for &lt;rank createType="3"&gt; rows of itemoptionconstant.xml
/// (<see cref="ItemOptionConstantTable.Rank.Formula"/>; ItemOptionConstant::LoadLuaValues @0x1405d3490,
/// itemoptiondata_2.cpp:1594; ItemOptionValueRef::vfunc_1 @0x1405cf1e0, :424; FUN_1405ce670 @0x1405ce670, :339-1366).
/// Despite the XML attribute name "luaIndex", the KMS client evaluates every formula directly in C++ rather than calling Lua.
/// </summary>
public static class ItemOptionFormula
{
    /// <summary>What the formulas read of an item (itemdata &lt;option&gt; and &lt;limit&gt;): <see cref="LevelFactor"/> is
    /// optionLevelFactor, or optionLevel when that is 0; <see cref="EquipSubtype"/> the equip subtype (GetEquipSubtype, 0 for
    /// an item that is not equipment); <see cref="Job"/> the recommended job (ItemOptionValueRef::GetRecommendedJob
    /// @0x1405d2410, itemoptiondata_2.cpp:1355: the first job of recommendJobs, a sorted set, that is not 0 or 1, else 0);
    /// <see cref="ManyJobs"/> whether recommendJobs holds more than one job.</summary>
    public readonly record struct Item(int LevelFactor, int EquipSubtype, int Job, int OptionLevel, bool ManyJobs);

    /// <summary>ItemOptionValueRef::vfunc_1 (@0x1405cf1e0, itemoptiondata_2.cpp:424-433): base value plus positive computed value.</summary>
    public static int ResolveValue(in Item item, int stat, uint luaIndex, int baseValue, int rank)
    {
        int computed = Compute(item, stat, luaIndex, rank);
        int value = 0;
        if (baseValue != 0) value += baseValue;
        if (computed > 0) value += computed;
        return value;
    }

    static double Round(double v) => Math.Round(v, MidpointRounding.AwayFromZero);

    /// <summary>ItemOptionValueRef::FUN_1405ce670 (@0x1405ce670, itemoptiondata_2.cpp:339-421).</summary>
    public static int Compute(in Item item, int stat, uint luaIndex, int rank)
    {
        if (luaIndex == 0) return 0;
        int level = item.LevelFactor;
        int equipSubtype = item.EquipSubtype;
        int job = item.Job;
        int optionLevel = item.OptionLevel;
        switch (stat)
        {
            case 0:
                return ComputeStr(equipSubtype, job, optionLevel);
            case 1:
                return ComputeDex(equipSubtype, job, optionLevel);
            case 2:
                return ComputeInt(equipSubtype, job, optionLevel, item.ManyJobs);
            case 3:
                return ComputeLuk(equipSubtype, job, optionLevel);
            case 0x11:
                return ComputeCritRate(equipSubtype, rank);
            case 4:
                if (luaIndex == 1) return ComputeHpPrimary(equipSubtype, level, rank, optionLevel);
                if (luaIndex == 3) return ComputeHpSecondary(equipSubtype, level);
                if (luaIndex == 4) return ComputeHpPrimary(equipSubtype, level, rank, optionLevel) + ComputeHpSecondary(equipSubtype, level);
                break;
            case 0x15:
                return ComputeAccuracy(level);
            case 0x17:
                return ComputeAttackSecondary(equipSubtype, level);
            case 0x19:
                return ComputePhysResist(equipSubtype, level, rank);
            case 0x18:
                if (luaIndex == 1) return ComputeMagicAttackPrimary(level, rank);
                if (luaIndex == 3) return ComputeAttackSecondary(equipSubtype, level);
                if (luaIndex == 4) return ComputeMagicAttackPrimary(level, rank) + ComputeAttackSecondary(equipSubtype, level);
                break;
            case 0x1a:
                if (luaIndex == 1) return ComputeMagicResistPrimary(equipSubtype, level, rank);
                if (luaIndex == 3) return ComputeMagicResistSecondary(equipSubtype, level, rank);
                if (luaIndex == 4) return ComputeMagicResistPrimary(equipSubtype, level, rank) + ComputeMagicResistSecondary(equipSubtype, level, rank);
                break;
            case 0x14:
                if (luaIndex == 1) return ComputeDefensePrimary(equipSubtype, job, level, rank, optionLevel);
                if (luaIndex == 3) return ComputeDefenseSecondary(equipSubtype, job, level, rank, optionLevel);
                if (luaIndex == 4)
                    return ComputeDefensePrimary(equipSubtype, job, level, rank, optionLevel)
                        + ComputeDefenseSecondary(equipSubtype, job, level, rank, optionLevel);
                break;
            case 0x1b:
                return ComputeWeaponAttack(luaIndex, equipSubtype, level, rank, optionLevel, negate: true);
            case 0x1c:
                if (luaIndex is 1 or 2)
                    return ComputeWeaponAttack(luaIndex, equipSubtype, level, rank, optionLevel, negate: false);
                if (luaIndex == 4)
                    return ComputeWeaponAttack(1, equipSubtype, level, rank, optionLevel, negate: false)
                        + ComputeWeaponMaxAdd(luaIndex, equipSubtype, level, rank, optionLevel);
                if (luaIndex == 5)
                    return ComputeWeaponAttack(2, equipSubtype, level, rank, optionLevel, negate: false)
                        + ComputeWeaponMaxAdd(luaIndex, equipSubtype, level, rank, optionLevel);
                break;
        }
        return 0;
    }

    // @0x1405cf260 (itemoptiondata_2.cpp:436)
    static int ComputePhysResist(int equipSubtype, int level, int rank) => equipSubtype switch
    {
        0x12 => (int)LinearScaleAdd(level, 3.0, 1.0, GetRankMultiplier(rank)),
        0x13 => (int)LinearScaleAdd(level, 3.0, 1.5, GetRankMultiplier(rank)),
        0x28 => GetRankFlatValue(rank),
        0x15 => CubicTiered(level, 1.0),
        _ => 0,
    };

    // @0x1405cf350 (itemoptiondata_2.cpp:453)
    static int ComputeMagicResistPrimary(int equipSubtype, int level, int rank) => equipSubtype switch
    {
        0xc => (int)LinearScaleAll(level, 4.5, 1.0, GetRankMultiplier(rank)),
        0x14 => (int)LinearScaleAll(level, 4.0, 1.5, GetRankMultiplier(rank)),
        0x28 or 0x29 => GetRankFlatValue(rank),
        _ => 0,
    };

    // @0x1405cf430 (itemoptiondata_2.cpp:469)
    static int ComputeMagicResistSecondary(int equipSubtype, int level, int rank)
    {
        if (equipSubtype == 0x28) return CubicTiered(level, 1.0);
        double scale = rank switch { 1 => 0.4, 2 => 0.55, 3 => 0.7, 4 => 0.85, _ => 1.0 };
        return CubicTiered(level, scale);
    }

    // @0x1405cf510 (itemoptiondata_2.cpp:491)
    static int ComputeMagicAttackPrimary(int level, int rank)
    {
        double scale = rank switch { 1 => 0.925, 2 => 1.0175, 3 => 1.11, 4 => 1.2025, 5 or 6 => 1.2825, _ => 1.0 };
        if (level < 58) return (int)Round(Round(level * 0.5502 + 0.1806) * scale);
        level -= level % 2;
        return (int)Round((level * 0.2751 + 16.136) * scale);
    }

    // @0x1405cf650 (itemoptiondata_2.cpp:510)
    static int ComputeAttackSecondary(int equipSubtype, int level)
    {
        double value = EvalCubic(level, -3.8e-06, 0.0009, 0.0294);
        if (equipSubtype >= 50 && equipSubtype <= 56) value *= 1.8;
        return (int)(3.0 + Round(value));
    }

    // @0x1405cf6e0 (itemoptiondata_2.cpp:519)
    static int ComputeHpPrimary(int equipSubtype, int level, int rank, int optionLevel)
    {
        switch (equipSubtype)
        {
            case 0xc:
            case 0x12:
            case 0x13:
            case 0x14:
            case 0x15:
                if (level <= 50) return 0;
                if (optionLevel < 60 && rank >= 5 && level >= 53)
                    return (int)Round(600.0 * 0.6 * Math.Pow(1.06, level - 53));
                if (optionLevel >= 60 && rank >= 4)
                {
                    double baseVal = 600.0;
                    if (rank == 4) baseVal *= 0.6;
                    else if (rank == 6) baseVal *= 1.2624;
                    return (int)Round(baseVal * 0.6 * Math.Pow(1.06, level - ((level / 10 - 6) * 6 + 53)));
                }
                return (int)Round((level - 50) * 6.5);
            case 0x1e:
            case 0x1f:
            case 0x20:
            case 0x21:
            case 0x22:
            case 0x32:
            case 0x33:
            case 0x34:
            case 0x35:
            case 0x36:
            case 0x37:
            case 0x38:
                if (level <= 5) return 0;
                double rankFactor = rank switch { 1 => 0.3, 2 => 0.4, 3 => 0.5, 4 => 0.6, 5 => 0.7, 6 => 0.8, _ => 0.3 };
                double slotFactor = equipSubtype switch
                {
                    0x1f or 0x22 => 0.3,
                    0x20 => 0.04,
                    0x33 or 0x34 or 0x36 or 0x37 => 0.2,
                    0x32 or 0x35 or 0x38 => 0.4,
                    _ => 0.1,
                };
                return (int)Round(level * 1.2884 - rankFactor * slotFactor * 6.56);
        }
        return 0;
    }

    // @0x1405cfb10 (itemoptiondata_2.cpp:605)
    static int ComputeHpSecondary(int equipSubtype, int level)
    {
        double value = EvalCubic(level, -7e-05, 0.0162, 0.1656) - 0.5098;
        if (equipSubtype == 0x16) value *= 1.8;
        int n = (int)Round(value);
        if (n <= 6) return n + 4;
        if (n <= 8) return n + 5;
        if (n <= 10) return n + 6;
        if (n <= 13) return n + 7;
        if (n <= 15) return n + 8;
        if (n <= 19) return n + 9;
        if (n <= 21) return n + 10;
        if (n <= 24) return n + 11;
        if (n <= 27) return n + 12;
        if (n <= 31) return n + 13;
        if (n <= 36) return n + 14;
        if (n <= 41) return n + 15;
        if (n <= 45) return n + 16;
        if (n <= 52) return n + 17;
        if (n <= 62) return n + 18;
        if (n <= 74) return n + 19;
        return n + 20;
    }

    // @0x1405cfd10 (itemoptiondata_2.cpp:649)
    static int ComputeAccuracy(int level) => (int)Round(1.6 * level + 75.4);

    // @0x1405cfd50 (itemoptiondata_2.cpp:655)
    static int ComputeStr(int equipSubtype, int job, int optionLevel)
    {
        double jobFactor = 0.0;
        double levelTerm;
        double statFactor = 1.0;
        if (optionLevel <= 50)
        {
            if (equipSubtype == 0x16) statFactor = 1.8;
            levelTerm = optionLevel - 20;
            jobFactor = job switch { 0 => 1.0, 10 or 20 or 90 => 2.0, _ => 0.0 };
        }
        else
        {
            statFactor = equipSubtype == 0x16 ? 1.8 : 2.0;
            levelTerm = optionLevel * 2 - 90;
            jobFactor = job switch { 0 => 1.0, 10 or 20 or 90 => 3.0, _ => 0.0 };
        }
        return jobFactor == 0.0 ? 0 : (int)Round(levelTerm / 6.0 * jobFactor * statFactor);
    }

    // @0x1405cfec0 (itemoptiondata_2.cpp:702)
    static int ComputeDex(int equipSubtype, int job, int optionLevel)
    {
        double jobFactor = 0.0;
        double levelTerm;
        double statFactor = 1.0;
        if (optionLevel <= 50)
        {
            if (equipSubtype == 0x16) statFactor = 1.8;
            levelTerm = optionLevel - 20;
            jobFactor = job switch { 0 => 1.0, 50 or 60 or 100 => 2.0, _ => 0.0 };
        }
        else
        {
            statFactor = equipSubtype == 0x16 ? 1.8 : 2.0;
            levelTerm = optionLevel * 2 - 90;
            jobFactor = job switch { 0 => 1.0, 50 or 60 or 100 => 3.0, _ => 0.0 };
        }
        return jobFactor == 0.0 ? 0 : (int)Round(levelTerm / 6.0 * jobFactor * statFactor);
    }

    // @0x1405d0030 (itemoptiondata_2.cpp:749)
    static int ComputeInt(int equipSubtype, int job, int optionLevel, bool multiJob)
    {
        double jobFactor = 0.0;
        double levelTerm;
        double statFactor = 1.0;
        if (optionLevel <= 50)
        {
            if (equipSubtype == 0x16) statFactor = 1.8;
            levelTerm = optionLevel - 20;
            jobFactor = job switch { 0 => 1.0, 30 or 40 or 110 => 2.0, _ => 0.0 };
            if (multiJob && job == 100) jobFactor = 2.0;
        }
        else
        {
            statFactor = equipSubtype == 0x16 ? 1.8 : 2.0;
            levelTerm = optionLevel * 2 - 90;
            jobFactor = job switch { 0 => 1.0, 30 or 40 or 110 => 3.0, _ => 0.0 };
            if (multiJob && job == 100) jobFactor = 3.0;
        }
        return jobFactor == 0.0 ? 0 : (int)Round(levelTerm / 6.0 * jobFactor * statFactor);
    }

    // @0x1405d01e0 (itemoptiondata_2.cpp:800)
    static int ComputeLuk(int equipSubtype, int job, int optionLevel)
    {
        double jobFactor = 0.0;
        double levelTerm;
        double statFactor = 1.0;
        if (optionLevel <= 50)
        {
            if (equipSubtype == 0x16) statFactor = 1.8;
            levelTerm = optionLevel - 20;
            jobFactor = job switch { 0 => 1.0, 70 or 80 => 2.0, _ => 0.0 };
        }
        else
        {
            statFactor = equipSubtype == 0x16 ? 1.8 : 2.0;
            levelTerm = optionLevel * 2 - 90;
            jobFactor = job switch { 0 => 1.0, 70 or 80 => 3.0, _ => 0.0 };
        }
        return jobFactor == 0.0 ? 0 : (int)Round(levelTerm / 6.0 * jobFactor * statFactor);
    }

    // @0x1405d0340 (itemoptiondata_2.cpp:845)
    static int ComputeCritRate(int equipSubtype, int rank) => equipSubtype switch
    {
        >= 0x1e and <= 0x22 => rank switch { 1 => 6, 2 => 7, 3 => 8, 4 => 9, 5 or 6 => 10, _ => 0 },
        0x28 or 0x29 or (>= 0x32 and <= 0x38) => rank switch { 1 => 12, 2 => 14, 3 => 16, 4 => 18, 5 or 6 => 20, _ => 0 },
        _ => 0,
    };

    // @0x1405d04a0 (itemoptiondata_2.cpp:888)
    static int ComputeDefensePrimary(int equipSubtype, int job, int level, int rank, int optionLevel)
    {
        double baseVal = 9.0;
        for (int i = 2; i <= level; i++)
            baseVal += i >= 50 ? baseVal * 0.06 : i / 10.0 * 4.0 + 1.0;
        int extra = 0;
        if (optionLevel >= 50 && rank >= 4)
        {
            double rankScale = DefenseExtraScale(rank, optionLevel);
            double baseScale = DefenseExtraScale(4, optionLevel);
            double rankValue = Round(baseVal * DefenseSlotFactor(equipSubtype) * GetJobMultiplier(job) * MainRankFactor(rank)) * rankScale;
            double baseValue = Round(baseVal * DefenseSlotFactor(equipSubtype) * GetJobMultiplier(job) * MainRankFactor(4)) * baseScale;
            extra = (int)Round(rankValue + baseValue * (rank - 4));
        }
        return (int)(Round(baseVal * DefenseSlotFactor(equipSubtype) * GetJobMultiplier(job) * MainRankFactor(rank)) + extra);
    }

    // @0x1405d0780 (itemoptiondata_2.cpp:911)
    static int ComputeDefenseSecondary(int equipSubtype, int job, int level, int rank, int optionLevel)
    {
        double baseVal = 9.0;
        for (int i = 2; i <= level; i++)
            baseVal += i >= 50 ? baseVal * 0.06 : i / 10.0 * 4.0 + 1.0;
        bool accessory = equipSubtype is 0xc or 18 or 19 or 20;
        int extra = 0;
        if (optionLevel >= 50 && rank >= 4)
        {
            double rankScale = DefenseExtraScale(rank, optionLevel);
            double baseScale = DefenseExtraScale(4, optionLevel);
            double rankValue, baseValue;
            if (accessory)
            {
                rankValue = Round(baseVal * DefenseSlotFactor(equipSubtype) * AccessoryDefenseRankFactor(rank)) * rankScale;
                baseValue = Round(baseVal * DefenseSlotFactor(equipSubtype) * AccessoryDefenseRankFactor(4)) * baseScale;
            }
            else
            {
                rankValue = Round(baseVal * DefenseSlotFactor(equipSubtype) * GetJobMultiplier(job) * SubRankFactor(rank)) * rankScale;
                baseValue = Round(baseVal * DefenseSlotFactor(equipSubtype) * GetJobMultiplier(job) * SubRankFactor(4)) * baseScale;
            }
            extra = (int)Round(rankValue + baseValue * (rank - 4));
        }
        if (accessory)
            return (int)(Round(baseVal * DefenseSlotFactor(equipSubtype) * AccessoryDefenseRankFactor(rank)) + extra);
        return Math.Max((int)(Round(baseVal * DefenseSlotFactor(equipSubtype) * GetJobMultiplier(job) * SubRankFactor(rank)) + extra), 4);
    }

    // @0x1405d0c10 (itemoptiondata_2.cpp:958)
    static int ComputeWeaponAttack(uint luaIndex, int equipSubtype, int level, int rank, int optionLevel, bool negate)
    {
        double baseVal = 5.0;
        for (int i = 2; i <= level; i++)
            baseVal += i >= 50 ? baseVal * 0.06 : i / 30.0 * 20.0 - 0.8;
        baseVal = RoundToTenth(baseVal * WeaponBaseFactor(equipSubtype));
        double scale = WeaponSpreadFactor(equipSubtype) * luaIndex;
        if (negate) scale *= -1.0;
        int extra = ComputeWeaponExtra(luaIndex, equipSubtype, level, rank, optionLevel);
        if (optionLevel >= 60) extra = (int)Round(extra * (1.0 + scale));
        return (int)(Round(baseVal * MainRankFactor(rank) * (1.0 + scale)) + extra);
    }

    // @0x1405d0dd0 (itemoptiondata_2.cpp:979)
    static int ComputeWeaponMaxAdd(uint luaIndex, int equipSubtype, int level, int rank, int optionLevel)
    {
        double baseVal = 5.0;
        for (int i = 2; i <= level; i++)
            baseVal += i >= 50 ? baseVal * 0.06 : i / 30.0 * 20.0 - 0.8;
        baseVal = RoundToTenth(baseVal * WeaponBaseFactor(equipSubtype == 0x36 ? 0x34 : equipSubtype));
        double scale = WeaponSpreadFactor(equipSubtype);
        int extra = ComputeWeaponMaxExtra(luaIndex, equipSubtype, level, rank, optionLevel);
        int value = (int)(baseVal * SubRankFactor(rank) * (1.0 + scale) + extra);
        return Math.Max(value, 2);
    }

    // @0x1405d0f90 (itemoptiondata_2.cpp:1001)
    static int ComputeWeaponExtra(uint luaIndex, int equipSubtype, int level, int rank, int optionLevel)
    {
        double rankScale = 0.0, baseScale = 0.0;
        if (optionLevel < 60)
        {
            baseScale = 0.9828;
            rankScale = rank switch { 4 => 0.9828, 5 or 6 => 2.0589, _ => 0.0 };
        }
        else if (optionLevel < 70)
        {
            baseScale = 1.531;
            rankScale = rank switch { 4 => 1.531, 5 => 1.8285, 6 => 2.118, _ => 0.0 };
        }
        else if (optionLevel < 80)
        {
            baseScale = 2.4979;
            rankScale = rank switch { 4 => 2.4979, 5 => 2.5491, 6 => 2.6866, _ => 0.0 };
        }
        double baseVal = 5.0;
        for (int i = 2; i <= level; i++)
            baseVal += i >= 50 ? baseVal * 0.06 : i / 30.0 * 20.0 - 0.8;
        baseVal = RoundToTenth(baseVal * WeaponBaseFactor(equipSubtype));
        double spread = WeaponSpreadFactor(equipSubtype) * luaIndex;
        double rankLow = Round(baseVal * MainRankFactor(rank) * (1.0 - spread));
        double rankHigh = Round(baseVal * MainRankFactor(rank) * (1.0 + spread));
        double rankAvg = (rankLow + rankHigh) / 2.0 * rankScale;
        double baseLow = Round(baseVal * MainRankFactor(4) * (1.0 - spread));
        double baseHigh = Round(baseVal * MainRankFactor(4) * (1.0 + spread));
        double baseAvg = (baseLow + baseHigh) / 2.0 * baseScale;
        return optionLevel >= 50 && rank >= 4 ? (int)Round(rankAvg + baseAvg * (rank - 4)) : 0;
    }

    // @0x1405d1440 (itemoptiondata_2.cpp:1056): rankScale/baseScale are unused in the shipped client formula too.
    static int ComputeWeaponMaxExtra(uint luaIndex, int equipSubtype, int level, int rank, int optionLevel)
    {
        double baseVal = 5.0;
        for (int i = 2; i <= level; i++)
            baseVal += i >= 50 ? baseVal * 0.06 : i / 30.0 * 20.0 - 0.8;
        baseVal = RoundToTenth(baseVal * WeaponBaseFactor(equipSubtype == 0x36 ? 0x34 : equipSubtype));
        double spread = WeaponSpreadFactor(equipSubtype);
        double rankValue = baseVal * SubRankFactor(rank) * (1.0 + spread);
        double baseValue = baseVal * SubRankFactor(4) * (1.0 + spread);
        return optionLevel >= 50 && rank >= 4 ? (int)Round(rankValue + baseValue * (rank - 4)) : 0;
    }

    // @0x1405d17c0 (itemoptiondata_2.cpp:1111)
    static int CubicTiered(int level, double scale)
    {
        int value = (int)Round((EvalCubic(level, 1e-05, -0.003, 0.367) + 4.8841) * scale);
        if (value < 5) return value + 3;
        if (value == 5) return value + 4;
        return value + 5;
    }

    // @0x1405d1850 (itemoptiondata_2.cpp:1122)
    static double LinearScaleAdd(int level, double baseVal, double step, double scale) =>
        Round((level - 12) * step / 1.5 * scale + baseVal);

    // @0x1405d18a0 (itemoptiondata_2.cpp:1128)
    static double LinearScaleAll(int level, double baseVal, double step, double scale) =>
        Round(((level - 12) * step + baseVal) / 1.5 * scale);

    // @0x1405d18f0 (itemoptiondata_2.cpp:1134)
    static double EvalCubic(int level, double a, double b, double c) =>
        Math.Pow(level, 3) * a + Math.Pow(level, 2) * b + level * c;

    // @0x1405d1960 (itemoptiondata_2.cpp:1140)
    static int GetRankFlatValue(int rank) => rank switch { 1 => 2, 2 => 4, 3 => 7, 4 => 9, 5 or 6 => 12, _ => 0 };

    // @0x1405d19f0 (itemoptiondata_2.cpp:1155)
    static double GetRankMultiplier(int rank) => rank switch { 2 => 1.1, 3 => 1.2, 4 => 1.3, 5 or 6 => 1.4, _ => 1.0 };

    // @0x1405d1aa0 (itemoptiondata_2.cpp:1170)
    static double MainRankFactor(int rank) => rank switch { 1 => 0.9, 2 => 0.98, 3 => 1.06, 4 => 1.14, 5 => 1.21, 6 => 1.4, _ => 0.0 };

    // @0x1405d1b70 (itemoptiondata_2.cpp:1186)
    static double SubRankFactor(int rank) => rank switch { 1 => 0.1, 2 => 0.12, 3 => 0.14, 4 => 0.16, 5 => 0.18, 6 => 0.2, _ => 0.0 };

    // @0x1405d1c40 (itemoptiondata_2.cpp:1202)
    static double DefenseExtraScale(int rank, int optionLevel)
    {
        if (optionLevel < 60) return rank switch { 4 => 0.9846, 5 or 6 => 2.061, _ => 0.0 };
        if (optionLevel < 70) return rank switch { 4 => 1.531, 5 => 1.833, 6 => 2.132, _ => 0.0 };
        return rank switch { 4 => 3.248, 5 => 3.105, 6 => 3.127, _ => 0.0 };
    }

    // @0x1405d1d70 (itemoptiondata_2.cpp:1236)
    static double DefenseSlotFactor(int equipSubtype) => equipSubtype switch
    {
        0xc or 0x12 or 0x13 or 0x14 or 0x15 => 0.05,
        0xd => 0.21,
        0xe => 0.32,
        0xf => 0.3,
        0x10 or 0x11 => 0.06,
        0x29 => 0.15,
        0x16 => 0.62,
        _ => 0.0,
    };

    // @0x1405d1e70 (itemoptiondata_2.cpp:1265)
    static double GetJobMultiplier(int job) => job switch
    {
        0 => 0.8, 1 => 0.9, 10 => 1.1, 20 => 1.0, 30 => 0.9, 40 => 0.88, 50 => 0.93,
        60 => 0.95, 70 => 0.95, 80 => 0.9, 90 => 0.97, 100 => 1.0, 110 => 0.9,
        _ => 0.0,
    };

    // @0x1405d2020 (itemoptiondata_2.cpp:1288)
    static double AccessoryDefenseRankFactor(int rank) => rank switch { 1 => 0.4, 2 => 0.55, 3 => 0.7, 4 => 0.85, 5 or 6 => 1.0, _ => 0.0 };

    // @0x1405d20f0 (itemoptiondata_2.cpp:1304)
    static double WeaponBaseFactor(int equipSubtype) => equipSubtype switch
    {
        0x1e => 1.0526315789473684,
        0x1f => 0.9809523809523809,
        0x20 => 0.95,
        0x21 => 0.8363636363636363,
        0x22 => 0.95,
        0x32 => 1.1578947368421053,
        0x33 => 0.9809523809523809,
        0x34 => 1.2,
        0x35 => 1.1666666666666667,
        0x36 => 1.0717948717948718,
        0x37 => 1.0761904761904761,
        0x38 => 1.0105263157894737,
        _ => 0.0,
    };

    // @0x1405d2250 (itemoptiondata_2.cpp:1326)
    static double WeaponSpreadFactor(int equipSubtype) => equipSubtype switch
    {
        0x1e => 0.05, 0x1f => 0.15, 0x20 => 0.02, 0x21 => 0.05, 0x22 => 0.15,
        0x32 => 0.1, 0x33 => 0.05, 0x34 => 0.05, 0x35 => 0.1, 0x36 => 0.1, 0x37 => 0.05, 0x38 => 0.1,
        _ => 0.0,
    };

    // @0x1405d23b0 (itemoptiondata_2.cpp:1348)
    static double RoundToTenth(double value) => Math.Floor(value * 10.0 + 0.5 + 1e-06) / 10.0;
}
