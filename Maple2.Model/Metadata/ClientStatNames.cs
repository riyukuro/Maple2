using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

// The client's stat type names that the server keeps as basic stats, and the client's special ability ids that the
// server's SpecialAttribute numbers differently. One table for the ingest of the client's SpecialAbility rows
// (ClientSpecialAbility) and for the stats of items whose options come from the client's option tables
// (StatsManager), which keep the client's special ability ids as the client reads them on the wire.
public static class ClientStatNames {
    // The basic stats by the client's type name. Flat ones are valueType 1, rates (and abp, pen) valueType 2.
    // finalAttackPower is chosen here: the server has no final attack stat of its own, and the data pack writes the
    // same rows as finalpaprate and finalmaprate (70002591, 90000764). defensive_damageV (id 171, valueType 1) is the
    // physical and magic resistance value pair: the data pack writes the same rows as DefensiveProperty papDamageV and
    // mapDamageV (10800283, Secret Art: Mark's debuff, "decreases physical and magic resistance"), and the client's
    // values (-45 to -100 by level) equal the third value of skill 10800281's stringParam at each level.
    public static readonly IReadOnlyDictionary<string, BasicAttribute[]> Basic =
        new Dictionary<string, BasicAttribute[]>(StringComparer.OrdinalIgnoreCase) {
            ["str"] = [BasicAttribute.Strength],
            ["dex"] = [BasicAttribute.Dexterity],
            ["int"] = [BasicAttribute.Intelligence],
            ["luk"] = [BasicAttribute.Luck],
            ["hp"] = [BasicAttribute.Health],
            ["hp_rgp"] = [BasicAttribute.HpRegen],
            ["sp"] = [BasicAttribute.Spirit],
            ["sp_rgp"] = [BasicAttribute.SpRegen],
            ["ep"] = [BasicAttribute.Stamina],
            ["ep_inv"] = [BasicAttribute.StaminaRegenInterval],
            ["asp"] = [BasicAttribute.AttackSpeed],
            ["msp"] = [BasicAttribute.MovementSpeed],
            ["atp"] = [BasicAttribute.Accuracy],
            ["evp"] = [BasicAttribute.Evasion],
            ["cap"] = [BasicAttribute.CriticalRate],
            ["cad"] = [BasicAttribute.CriticalDamage],
            ["car"] = [BasicAttribute.CriticalEvasion],
            ["ndd"] = [BasicAttribute.Defense],
            ["abp"] = [BasicAttribute.PerfectGuard],
            ["pap"] = [BasicAttribute.PhysicalAtk],
            ["map"] = [BasicAttribute.MagicalAtk],
            ["par"] = [BasicAttribute.PhysicalRes],
            ["mar"] = [BasicAttribute.MagicalRes],
            ["pen"] = [BasicAttribute.Piercing],
            ["rmsp"] = [BasicAttribute.MountSpeed],
            ["bap"] = [BasicAttribute.BonusAtk],
            ["strRate"] = [BasicAttribute.Strength],
            ["dexRate"] = [BasicAttribute.Dexterity],
            ["intRate"] = [BasicAttribute.Intelligence],
            ["lukRate"] = [BasicAttribute.Luck],
            ["hpRate"] = [BasicAttribute.Health],
            ["hpInvRate"] = [BasicAttribute.HpRegenInterval],
            ["spRate"] = [BasicAttribute.Spirit],
            ["spInvRate"] = [BasicAttribute.SpRegenInterval],
            ["epRate"] = [BasicAttribute.Stamina],
            ["epInvRate"] = [BasicAttribute.StaminaRegenInterval],
            ["aspRate"] = [BasicAttribute.AttackSpeed],
            ["mspRate"] = [BasicAttribute.MovementSpeed],
            ["rmspRate"] = [BasicAttribute.MountSpeed],
            ["atpRate"] = [BasicAttribute.Accuracy],
            ["evpRate"] = [BasicAttribute.Evasion],
            ["capRate"] = [BasicAttribute.CriticalRate],
            ["carRate"] = [BasicAttribute.CriticalEvasion],
            ["nddRate"] = [BasicAttribute.Defense],
            ["jmpRate"] = [BasicAttribute.JumpHeight],
            ["papRate"] = [BasicAttribute.PhysicalAtk],
            ["mapRate"] = [BasicAttribute.MagicalAtk],
            ["parRate"] = [BasicAttribute.PhysicalRes],
            ["marRate"] = [BasicAttribute.MagicalRes],
            ["wapRate"] = [BasicAttribute.MinWeaponAtk, BasicAttribute.MaxWeaponAtk],
            ["improve_stat_wap_u"] = [BasicAttribute.MaxWeaponAtk],
            ["finalAttackPower"] = [BasicAttribute.PhysicalAtk, BasicAttribute.MagicalAtk],
            ["defensive_damageV"] = [BasicAttribute.PhysicalRes, BasicAttribute.MagicalRes],
        };

    // The client's special ability ids (the row order of table/specialabilitystringtable.xml, the id the client reads
    // from an item's special options) whose SpecialAttribute of the same number is another stat, with the client's
    // type name and whether the client keeps it as a rate (valueType 2). Every other id up to 179 and from 202 on
    // means what the SpecialAttribute of that number means. The client option tables use id 6 (wapRate, the weapon
    // attack gemstones); the rest are listed so that no client id lands on a stat of another meaning.
    public static readonly IReadOnlyDictionary<int, (string Name, bool Rate)> SpecialIds = new Dictionary<int, (string, bool)> {
        [5] = ("finalAttackPower", true),
        [6] = ("wapRate", true),
        [10] = ("atpToBap", true),
        [40] = ("strRate", true),
        [41] = ("dexRate", true),
        [42] = ("intRate", true),
        [43] = ("lukRate", true),
        [44] = ("hpRate", true),
        [45] = ("hpInvRate", true),
        [46] = ("spRate", true),
        [47] = ("spInvRate", true),
        [50] = ("epRate", true),
        [51] = ("epInvRate", true),
        [52] = ("aspRate", true),
        [53] = ("mspRate", true),
        [111] = ("strToInt", true),
        [116] = ("rmspRate", true),
        [119] = ("atpRate", true),
        [120] = ("evpRate", true),
        [121] = ("capRate", true),
        [122] = ("carRate", true),
        [123] = ("nddRate", true),
        [124] = ("jmpRate", true),
        [125] = ("papRate", true),
        [126] = ("mapRate", true),
        [127] = ("parRate", true),
        [128] = ("marRate", true),
        [152] = ("str", false),
        [153] = ("dex", false),
        [154] = ("int", false),
        [155] = ("luk", false),
        [171] = ("defensive_damageV", false),
        [175] = ("defensive_physicaldamage", true),
        [176] = ("defensive_magicaldamage", true),
        [180] = ("hp", false),
        [181] = ("hp_rgp", false),
        [182] = ("sp", false),
        [183] = ("sp_rgp", false),
        [184] = ("ep", false),
        [185] = ("ep_inv", false),
        [186] = ("asp", false),
        [187] = ("msp", false),
        [188] = ("atp", false),
        [189] = ("evp", false),
        [190] = ("cap", false),
        [191] = ("cad", false),
        [192] = ("car", false),
        [193] = ("ndd", false),
        [194] = ("abp", true),
        [195] = ("pap", false),
        [196] = ("map", false),
        [197] = ("par", false),
        [198] = ("mar", false),
        [199] = ("pen", true),
        [200] = ("rmsp", false),
        [201] = ("bap", false),
    };

    // The server stats of a client special ability id on an item: true with the basic attributes it adds to (as a rate
    // of value / 1000 when Rate, else as a flat value) where the id is listed in SpecialIds; false where it means the
    // SpecialAttribute of that number. A listed id without a basic stat (the stat conversions atpToBap and strToInt,
    // the damage taken types) yields no attribute: an item stat cannot hold it.
    public static bool TryClientSpecial(int id, out IReadOnlyList<BasicAttribute> attributes, out bool rate) {
        if (!SpecialIds.TryGetValue(id, out (string Name, bool Rate) entry)) {
            attributes = [];
            rate = false;
            return false;
        }
        attributes = Basic.TryGetValue(entry.Name, out BasicAttribute[]? basic) ? basic : [];
        rate = entry.Rate;
        return true;
    }
}
