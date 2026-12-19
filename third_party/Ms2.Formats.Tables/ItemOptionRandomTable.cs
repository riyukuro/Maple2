using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/itemoptionrandom.xml as LoadItemOptionRandom (itemoptiondata_3.cpp:909) reads it: every &lt;option code pickCount
/// isRarePickOne statGroup&gt; whose feature is empty or on (IsElementFeatureEnabled), keyed by code; code 0 is dropped and
/// the first option of a code is kept. Its values are the &lt;v name statID weight&gt; children that pass the same test and
/// have a name (ItemOptionValueRandom, itemoptiondata_2.cpp:1378; weight 1 when missing). The client also drops a value
/// whose name is neither a stat nor a special ability; <see cref="Roll"/> takes that test from its caller.
/// </summary>
public static class ItemOptionRandomTable
{
    public struct Value
    {
        public string Name;
        /// <summary>The itemoptionvariation.xml row the value rolls from.</summary>
        public int StatId;
        public int Weight;
    }

    public sealed class Row
    {
        public int Code;
        public int PickCount;
        public bool RarePickOne;
        public int StatGroup;
        public List<Value> Values = new();
    }

    public static Dictionary<int, Row> Read(XElement root, RowPick pick)
    {
        var map = new Dictionary<int, Row>();
        if (root == null) return map;
        foreach (var e in root.Elements("option"))
        {
            if (!pick.FeatureEnabled(e)) continue;
            var row = new Row();
            TableAttr.Int(e, "code", ref row.Code);
            if (row.Code == 0 || map.ContainsKey(row.Code)) continue;
            TableAttr.Int(e, "pickCount", ref row.PickCount);
            int rare = 0;
            TableAttr.Int(e, "isRarePickOne", ref rare);
            row.RarePickOne = rare != 0;
            TableAttr.Int(e, "statGroup", ref row.StatGroup);
            foreach (var v in e.Elements("v"))
            {
                if (!pick.FeatureEnabled(v)) continue;
                string name = TableAttr.Str(v, "name") ?? "";
                if (name.Length == 0) continue;
                var value = new Value { Name = name, Weight = 1 };
                TableAttr.Int(v, "statID", ref value.StatId);
                TableAttr.Int(v, "weight", ref value.Weight);
                row.Values.Add(value);
            }
            map[row.Code] = row;
        }
        return map;
    }

    /// <summary>
    /// CItemData::FUN_14053eff0 (0x14053eff0, itemdata.cpp:1633): the random option code of an item at <paramref name="rarity"/>.
    /// A pet takes 0x3a2c941 at rarity 2, 0x3a2c942 at 3, 0x3a2c943 at 4, 0x3a2c944 at 5 and 6,
    /// else 0, and 0 without a constantID; any other item its randomID. 0 means the item rolls no random option.
    /// </summary>
    public static int Code(int randomId, bool pet, int constantId, int rarity)
    {
        if (!pet) return randomId;
        if (constantId == 0) return 0;
        return rarity switch { 2 => 0x3a2c941, 3 => 0x3a2c942, 4 => 0x3a2c943, 5 or 6 => 0x3a2c944, _ => 0 };
    }

    /// <summary>ItemOptionRandom::GetPickCount (itemoptiondata_2.cpp:2021): with isRarePickOne, 1 at rarity 2 and 0 at rarity 1;
    /// else pickCount.</summary>
    public static int PickCount(Row r, int rarity)
    {
        if (r.RarePickOne)
        {
            if (rarity == 2) return 1;
            if (rarity == 1) return 0;
        }
        return r.PickCount;
    }

    /// <summary>The option names of the exclusive armor group (FUN_1405f78f0, itemoptiondata_3.cpp:817): the stats 0x17, 0x18,
    /// 0, 2, 3, 1, 0xf, 0xd, 0x1f and the specials 0x1b, 0x1a, 9, 0xb, 0xc, 0x23 of statstringtable.xml and
    /// specialabilitystringtable.xml.</summary>
    public static readonly HashSet<string> ExclusiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pap", "map", "str", "int", "luk", "dex", "atp", "asp", "pen",
        "marpen", "parpen", "sgi", "sgi_elite", "sgi_boss", "skillCooldown",
    };

    /// <summary>g_mapSAAbilityList (specialability.cpp:117-164): the special abilities 0x18, 0x19, 0x12-0x17, 7, 9, 0xb, 0xc
    /// that share one random slot.</summary>
    public static readonly HashSet<string> SpecialGroupNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "nddincrease", "lddincrease", "iceDamage", "fireDamage", "darkDamage", "lightDamage", "poisonDamage", "thunderDamage",
        "finalAdditionalDamage", "sgi", "sgi_elite", "sgi_boss",
    };

    /// <summary>
    /// ItemOptionRandom::RollOptions (0x1405d3f70, itemoptiondata_2.cpp:1760) for option group 2: the values of
    /// <paramref name="known"/> names (a stat or a special ability) go to three weighted pickers: an exclusive-group name of a
    /// statGroup 2 option to the armor picker, a special-group name to the special picker, the rest to the main one. One pick
    /// of the armor picker and one of the special picker join the main picker with their pickers' total weight; then
    /// <see cref="PickCount"/> values are drawn without replacement (Unk_ItemOptionPicker::PickN, itemoptiondata_2.cpp:2812;
    /// fewer entries than the count rolls nothing). Each drawn value, skipping a second exclusive-group or special-group
    /// name, rolls its variation row (<see cref="ItemOptionVariationTable.Roll"/>); a roll of 0 does not count. The names come
    /// back in the order rolled. <paramref name="next"/> is the random source (the client's Unk_Random).
    /// </summary>
    public static List<(string Name, int Value)> Roll(Row r, int rarity, Dictionary<int, ItemOptionVariationTable.Row> variations,
        Func<string, bool> known, Func<uint> next)
    {
        var rolled = new List<(string, int)>();
        int count = PickCount(r, rarity);
        if (count <= 0) return rolled;
        var main = new Picker();
        var armor = new Picker();
        var special = new Picker();
        foreach (var v in r.Values)
        {
            if (known != null && !known(v.Name)) continue;
            uint w = unchecked((uint)v.Weight);
            if (r.StatGroup == 2 && ExclusiveNames.Contains(v.Name)) armor.Add(w, v);
            else if (SpecialGroupNames.Contains(v.Name)) special.Add(w, v);
            else main.Add(w, v);
        }
        if (armor.Total != 0 && armor.Pick(next, out var a)) main.Add(armor.Total, a);
        if (special.Total != 0 && special.Pick(next, out var s)) main.Add(special.Total, s);
        var picked = new List<Value>(count);
        if (!main.PickN(picked, count, next)) return rolled;
        bool haveExclusive = false, haveSpecial = false;
        foreach (var v in picked)
        {
            if (count <= 0) break;
            bool exclusive = r.StatGroup == 2 && ExclusiveNames.Contains(v.Name);
            bool grouped = SpecialGroupNames.Contains(v.Name);
            if (grouped && haveSpecial) continue;
            if (exclusive && haveExclusive) continue;
            int value = variations != null && variations.TryGetValue(v.StatId, out var vr) ? ItemOptionVariationTable.Roll(vr, next) : 0;
            if (value == 0) continue;
            rolled.Add((v.Name, value));
            haveExclusive |= ExclusiveNames.Contains(v.Name);
            haveSpecial |= grouped;
            count--;
        }
        return rolled;
    }

    /// <summary>Unk_ItemOptionPicker (itemoptiondata.h:178): weighted choice by cumulative weight; a weight below 1 is not
    /// added.</summary>
    sealed class Picker
    {
        readonly List<(uint Weight, Value Value)> entries = new();
        public uint Total;

        public void Add(uint weight, Value v)
        {
            if (weight < 1) return;
            Total += weight;
            entries.Add((weight, v));
        }

        public bool Pick(Func<uint> next, out Value v)
        {
            v = default;
            if (Total == 0) return false;
            uint roll = next() % Total + 1, cum = 0;
            foreach (var e in entries)
            {
                cum += e.Weight;
                if (cum >= roll) { v = e.Value; return true; }
            }
            return false;
        }

        public bool PickN(List<Value> output, int count, Func<uint> next)
        {
            if (Total == 0 || entries.Count < count) return false;
            var remain = new List<(uint Weight, Value Value)>(entries);
            uint total = Total;
            while (count > 0 && total != 0)
            {
                uint roll = next() % total + 1, cum = 0;
                int hit = -1;
                for (int i = 0; i < remain.Count; i++)
                {
                    cum += remain[i].Weight;
                    if (cum >= roll) { hit = i; break; }
                }
                if (hit < 0) return false;
                output.Add(remain[hit].Value);
                total -= remain[hit].Weight;
                remain.RemoveAt(hit);
                count--;
            }
            return true;
        }
    }
}
