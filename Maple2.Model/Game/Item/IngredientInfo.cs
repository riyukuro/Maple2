using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using Maple2.Model.Enum;

namespace Maple2.Model.Game;

[StructLayout(LayoutKind.Sequential, Pack = 4, Size = 12)]
public readonly struct IngredientInfo {
    [JsonIgnore] public readonly int Unknown; // never set: not stored
    // Stored JSON writes fields only when marked, and reads them back through the constructor.
    [JsonInclude] public readonly ItemTag Tag;
    [JsonInclude] public readonly int Amount;

    [JsonConstructor]
    public IngredientInfo(ItemTag tag, int amount) {
        Tag = tag;
        Amount = amount;
    }

    public static IngredientInfo operator *(in IngredientInfo self, double ratio) {
        return new IngredientInfo(self.Tag, (int) Math.Round(self.Amount * ratio));
    }
}
