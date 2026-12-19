using System.Numerics;
using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

public record ItemOptionConstantTable(
    IReadOnlyDictionary<int, IReadOnlyDictionary<int, ItemOptionConstant>> Options
) : Table;

public record ItemOptionRandomTable(
    IReadOnlyDictionary<int, IReadOnlyDictionary<int, ItemOption>> Options
) : Table;

public record ItemOptionStaticTable(
    IReadOnlyDictionary<int, IReadOnlyDictionary<int, ItemOption>> Options
) : Table;

public record ItemOptionConstant(
    IReadOnlyDictionary<BasicAttribute, int> Values,
    IReadOnlyDictionary<BasicAttribute, float> Rates,
    IReadOnlyDictionary<SpecialAttribute, int> SpecialValues,
    IReadOnlyDictionary<SpecialAttribute, float> SpecialRates);

public record ItemOption(
    float MultiplyFactor,
    ItemOption.Range<int> NumPick,
    ItemOption.Entry[] Entries
) {
    public readonly record struct Entry(
        BasicAttribute? BasicAttribute = null,
        SpecialAttribute? SpecialAttribute = null,
        Range<int>? Values = null,
        Range<float>? Rates = null);
    public readonly record struct Range<T>(T Min, T Max) where T : INumber<T>;
}

public record ItemOptionPickTable(
    IReadOnlyDictionary<int, IReadOnlyDictionary<int, ItemOptionPickTable.Option>> Options
) : Table {
    public record Option(
        IReadOnlyDictionary<BasicAttribute, int> ConstantValue,
        IReadOnlyDictionary<BasicAttribute, int> ConstantRate,
        IReadOnlyDictionary<BasicAttribute, int> StaticValue,
        IReadOnlyDictionary<BasicAttribute, int> StaticRate,
        IReadOnlyDictionary<BasicAttribute, int> RandomValue,
        IReadOnlyDictionary<BasicAttribute, int> RandomRate
    );
}

public record ItemVariationTable(
    IReadOnlyDictionary<BasicAttribute, ItemVariationTable.Range<int>[]> Values,
    IReadOnlyDictionary<BasicAttribute, ItemVariationTable.Range<float>[]> Rates,
    IReadOnlyDictionary<SpecialAttribute, ItemVariationTable.Range<int>[]> SpecialValues,
    IReadOnlyDictionary<SpecialAttribute, ItemVariationTable.Range<float>[]> SpecialRates
) : Table {
    public readonly record struct Range<T>(T Min, T Max, T Variation) where T : INumber<T>;
}

public record ItemEquipVariationTable(
    IReadOnlyDictionary<BasicAttribute, ItemEquipVariationTable.Set<int>[]> Values,
    IReadOnlyDictionary<BasicAttribute, ItemEquipVariationTable.Set<float>[]> Rates,
    IReadOnlyDictionary<SpecialAttribute, ItemEquipVariationTable.Set<int>[]> SpecialValues,
    IReadOnlyDictionary<SpecialAttribute, ItemEquipVariationTable.Set<float>[]> SpecialRates
) : Table {
    public record Set<T>(T Value, int Weight) where T : INumber<T>;
}

// The client's own item option tables, read at ingest with the client's readers (Ms2.Formats.Tables): Constants from
// table/itemoptionconstant.xml (ItemOptionConstantTable, the ranks of each constantID code in file order), Randoms from
// table/itemoptionrandom.xml (ItemOptionRandomTable, one row per randomID code) and Variations from
// table/itemoptionvariation.xml (ItemOptionVariationTable, the values a random option rolls). An option's name is
// mapped to the client's stat id (Stat, table/statstringtable.xml; -1 when the name is no stat) or else its special
// ability id (Special, table/specialabilitystringtable.xml; 0 when none), both compared without case as the client's
// FindStatByName and FindSpecialByName do; a value whose name is neither is dropped, as the client skips it.
// Empty when the data has no client option tables (the GMS2 profile): the server pack's option tables are used then.
public record ClientItemOptionTable(
    IReadOnlyDictionary<int, ClientItemOptionTable.ConstantRank[]> Constants,
    IReadOnlyDictionary<int, ClientItemOptionTable.RandomOption> Randoms,
    IReadOnlyDictionary<int, ClientItemOptionTable.Variation> Variations
) : Table {
    public static readonly ClientItemOptionTable Empty = new(
        new Dictionary<int, ConstantRank[]>(), new Dictionary<int, RandomOption>(), new Dictionary<int, Variation>());

    // A rank applies from its Grade up to the next rank's; Formula (createType 3) computes its stat values from the
    // item (LuaIndex) and adds them to Value.
    public record ConstantRank(int Grade, bool Formula, ConstantValue[] Values);

    public record ConstantValue(string Name, int Stat, int Special, int Value, uint LuaIndex);

    public record RandomOption(int PickCount, bool RarePickOne, int StatGroup, RandomValue[] Values);

    // VariationId is the Variations row the value rolls from (the client's statID attribute).
    public record RandomValue(string Name, int Stat, int Special, int VariationId, int Weight);

    public record Variation(int HighStat, VariationValue[] Values);

    public record struct VariationValue(int Value, uint Weight);
}
