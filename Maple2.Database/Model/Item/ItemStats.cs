using System.Diagnostics.CodeAnalysis;
using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Database.Model;

internal record ItemStats(Dictionary<BasicAttribute, BasicOption>[] BasicOption,
        Dictionary<SpecialAttribute, SpecialOption>[] SpecialOption, int MergeId = 0) {
    public ItemStats Copy() => new(
        Array.ConvertAll(BasicOption, options => new Dictionary<BasicAttribute, BasicOption>(options)),
        Array.ConvertAll(SpecialOption, options => new Dictionary<SpecialAttribute, SpecialOption>(options)), MergeId);

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator ItemStats?(Maple2.Model.Game.ItemStats? other) {
        if (other == null) {
            return null;
        }

        Maple2.Model.Game.ItemStats.Type[] values = Enum.GetValues<Maple2.Model.Game.ItemStats.Type>();
        var basicOption = new Dictionary<BasicAttribute, BasicOption>[values.Length];
        var specialOption = new Dictionary<SpecialAttribute, SpecialOption>[values.Length];
        foreach (Maple2.Model.Game.ItemStats.Type type in values) {
            basicOption[(int) type] = other[type].Basic;
            specialOption[(int) type] = other[type].Special;
        }

        return new ItemStats(basicOption, specialOption, other.MergeId);
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Maple2.Model.Game.ItemStats?(ItemStats? other) {
        return other == null ? null : new Maple2.Model.Game.ItemStats(other.BasicOption, other.SpecialOption, other.MergeId);
    }
}

internal record ItemEnchant(int Enchants, int EnchantExp, byte EnchantCharges, bool Tradeable, int Charges,
        Dictionary<BasicAttribute, BasicOption> BasicOptions, int ItemPriceExp = 0) {
    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator ItemEnchant?(Maple2.Model.Game.ItemEnchant? other) {
        return other == null ? null : new ItemEnchant(other.Enchants, other.EnchantExp, other.EnchantCharges,
            true, other.Charges, other.BasicOptions, other.ItemPriceExp); // Tradeable: an old column of the stored record, no longer used
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Maple2.Model.Game.ItemEnchant?(ItemEnchant? other) {
        return other == null ? null : new Maple2.Model.Game.ItemEnchant(other.Enchants, other.EnchantExp,
            other.EnchantCharges, other.Charges, other.BasicOptions, other.ItemPriceExp);
    }
}

internal record ItemLimitBreak(int Level, IDictionary<BasicAttribute, BasicOption> BasicOptions,
        IDictionary<SpecialAttribute, SpecialOption> SpecialOptions) {
    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator ItemLimitBreak?(Maple2.Model.Game.ItemLimitBreak? other) {
        return other == null ? null : new ItemLimitBreak(other.Level, other.BasicOptions, other.SpecialOptions);
    }

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Maple2.Model.Game.ItemLimitBreak?(ItemLimitBreak? other) {
        return other == null ? null :
            new Maple2.Model.Game.ItemLimitBreak(other.Level, other.BasicOptions, other.SpecialOptions);
    }
}
