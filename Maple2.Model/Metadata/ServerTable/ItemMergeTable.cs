using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Model.Metadata;

public record ItemMergeTable(
    IReadOnlyDictionary<int, Dictionary<int, ItemMergeTable.Entry>> Entries) : ServerTable {
    // Material item id -> table id: the material's property param1 in the played client's item data
    // (CItemData::GetMergeOptionId, itemdata.cpp:1197). Null when the ingest had no played client pack: the
    // table is then asked by the material's item id.
    public IReadOnlyDictionary<int, int>? TableIds { get; init; }

    public record Entry(
        int Slot,
        long MesoCost,
        ItemComponent[] Materials,
        IReadOnlyDictionary<BasicAttribute, Option> BasicOptions,
        IReadOnlyDictionary<SpecialAttribute, Option> SpecialOptions
    ) {
        // The slot's partLimit list in the client's Table/itemMergeOptionBase.xml: when it is not empty the
        // item's equip subtype must be in it (CItemMergeOptionTable::GetMergeData, itemmergeoptiontable.cpp:445).
        // Null in a row that was ingested before this field existed, or without the client's pack: not judged.
        public int[]? PartLimit { get; init; }
    }

    public record Option(
        Range<int>[] Values,
        Range<int>[] Rates,
        int[] Weights) {
        // The table keeps a step in Values or in Rates by the kind of the attribute and leaves the other
        // one 0. The client has one int range per step whatever the kind (CItemMergeOptionData::Load,
        // itemmergeoptiontable.cpp:333), a rate in thousandths.
        public Range<int> Step(int index) {
            return Values[index].Max != 0 ? Values[index] : Rates[index];
        }

        // The option's steps are in Rates.
        public bool IsRate => Array.TrueForAll(Values, value => value.Max == 0) && Array.Exists(Rates, rate => rate.Max != 0);

        // First step's minimum to last step's maximum: the range the client shows for the option.
        public Range<int> Bounds() {
            return Values.Length == 0 ? new Range<int>(0, 0) : new Range<int>(Step(0).Min, Step(Values.Length - 1).Max);
        }
    }

    public readonly record struct Range<T>(T Min, T Max) where T : INumber<T>;
}

