using System.Runtime.InteropServices;
using Maple2.Model.Enum;
using Maple2.PacketLib.Tools;

namespace Maple2.Model.Game;

[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 4)]
// The client keeps a basic option as one int (BaseOption). In an item's option groups it is always a
// flat value (CItemStatus::GetStatValue). In the enchant and limit break options it is a rate for the
// ratio stats and a flat value for the others; a rate is stored in thousandths and read back by
// GetRate as value / 1000. A table rate is rounded to the nearest thousandth: in float 0.251 * 1000
// is just below 251, so rounding down would lose one.
public readonly record struct BasicOption(int Value) {
    public BasicOption(float rate) : this((int) MathF.Round(rate * 1000f)) { }

    // CItemStatus::IsRatioStat: defense, minimum and maximum weapon attack.
    public static bool IsRatio(BasicAttribute attribute) {
        return attribute is BasicAttribute.Defense or BasicAttribute.MinWeaponAtk or BasicAttribute.MaxWeaponAtk;
    }

    // The basic options an item's option groups hold as a rate: the global data's option tables give these two no value.
    public static bool IsGroupRate(BasicAttribute attribute) {
        return attribute is BasicAttribute.Piercing or BasicAttribute.PerfectGuard;
    }

    // The basic options a limit break holds as a rate: the ratio stats, and piercing, which the global client's
    // UnlimitedEnchantOption.xml gives a rate and no value (UnlimitedEnchantTable::Load keeps the two apart).
    public static bool IsLimitBreakRate(BasicAttribute attribute) => IsRatio(attribute) || IsGroupRate(attribute);

    // The global data's gems give weapon attack only as a rate (58 of its 582 gems, none with a value); on every other
    // item it is a value.
    public static bool IsGemRate(BasicAttribute attribute) => attribute is BasicAttribute.MinWeaponAtk or BasicAttribute.MaxWeaponAtk;

    // The global client keeps the value (int) and the rate (float) apart, and reads both.
    public void WriteGms2(IByteWriter writer, bool isRate) {
        writer.WriteInt(isRate ? 0 : Value);
        writer.WriteFloat(isRate ? Value / 1000f : 0f);
    }

    public static BasicOption operator +(BasicOption self, BasicOption other) {
        return new BasicOption(self.Value + other.Value);
    }

    public static BasicOption operator -(BasicOption self, BasicOption other) {
        return new BasicOption(Math.Max(self.Value - other.Value, 0));
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 4)]
// The client keeps a special option as one int, like a basic option (BaseOption, read as an int by
// CItemOption::Deserialize, itemoptiondata_1.cpp:252-257). A rate is stored in thousandths, rounded to
// the nearest; a value is stored as it is.
public readonly record struct SpecialOption(int Value) {
    public SpecialOption(float rate) : this((int) MathF.Round(rate * 1000f)) { }

    // The global client keeps the rate and the value apart, both as floats, the rate first.
    public void WriteGms2(IByteWriter writer, SpecialAttribute attribute) {
        bool isRate = !attribute.IsValue();
        writer.WriteFloat(isRate ? Value / 1000f : 0f);
        writer.WriteFloat(isRate ? 0f : Value);
    }

    public static SpecialOption operator +(SpecialOption self, SpecialOption other) {
        return new SpecialOption(self.Value + other.Value);
    }

    public static SpecialOption operator -(SpecialOption self, SpecialOption other) {
        return new SpecialOption(Math.Max(self.Value - other.Value, 0));
    }
}

// The option a merge rolled: a basic attribute, or a special one when Basic is null. Value is the int the
// item keeps (a rate in thousandths, like every item option).
public readonly record struct MergeRoll(BasicAttribute? Basic, SpecialAttribute Special, int Value);

public readonly struct LockOption {
    private readonly BasicAttribute? basic;
    private readonly SpecialAttribute? special;
    private readonly bool lockValue;

    public LockOption(BasicAttribute attribute, bool lockValue = false) {
        basic = attribute;
        this.lockValue = lockValue;
    }

    public LockOption(SpecialAttribute attribute, bool lockValue = false) {
        special = attribute;
        this.lockValue = lockValue;
    }

    public bool TryGet(out BasicAttribute attribute, out bool valueLocked) {
        valueLocked = lockValue;
        if (basic == null) {
            attribute = 0;
            return false;
        }

        attribute = (BasicAttribute) basic;
        return true;
    }

    public bool TryGet(out SpecialAttribute attribute, out bool valueLocked) {
        valueLocked = lockValue;
        if (special == null) {
            attribute = 0;
            return false;
        }

        attribute = (SpecialAttribute) special;
        return true;
    }
}
