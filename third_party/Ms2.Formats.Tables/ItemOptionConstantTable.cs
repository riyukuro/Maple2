using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/itemoptionconstant.xml as CItemOptionTable's loader reads it (ItemOptionConstant, itemoptiondata_2.cpp:1493): every
/// &lt;option code&gt; whose feature is empty or on (IsElementFeatureEnabled, no locale test), code 0 dropped, and its
/// &lt;rank grade createType&gt; rows that pass the same test, in file order. A rank's values are its &lt;v name value
/// luaIndex&gt; children that pass the test and have a name. A plain rank keeps a value only when it is not 0
/// (ItemOptionValue). A createType 3 rank (ItemOptionConstant::LoadLuaValues, itemoptiondata_2.cpp:1594) keeps every named
/// value: its stat rows are ItemOptionValueRef, computed by the item formula from luaIndex and kept even when the value is
/// 0, while its special-ability rows need a value that is not 0; which name is a stat is the reader's caller's to decide
/// (statstringtable.xml), so <see cref="Value.Amount"/> 0 rows stay here.
/// The values are kept by option name; the caller maps a name to its stat or special ability (FindStatByName and
/// FindSpecialByName compare without case).
/// </summary>
public static class ItemOptionConstantTable
{
    public struct Value
    {
        public string Name;
        public int Amount;
        /// <summary>createType 3 only: the formula slot of a stat row.</summary>
        public uint LuaIndex;
    }

    public sealed class Rank
    {
        public int Grade;
        /// <summary>createType 3: the stat values come from the item formula (ItemOptionValueRef).</summary>
        public bool Formula;
        public List<Value> Values = new();
    }

    /// <summary>The ranks of each code in file order (a later &lt;option&gt; of a code adds its ranks after the earlier
    /// one's); empty when <paramref name="root"/> is null.</summary>
    public static Dictionary<int, List<Rank>> Read(XElement root, RowPick pick)
    {
        var map = new Dictionary<int, List<Rank>>();
        if (root == null) return map;
        foreach (var e in root.Elements("option"))
        {
            if (!pick.FeatureEnabled(e)) continue;
            int code = 0;
            TableAttr.Int(e, "code", ref code);
            if (code == 0) continue;
            foreach (var r in e.Elements("rank"))
            {
                if (!pick.FeatureEnabled(r)) continue;
                var rank = new Rank();
                TableAttr.Int(r, "grade", ref rank.Grade);
                int createType = 0;
                TableAttr.Int(r, "createType", ref createType);
                rank.Formula = createType == 3;
                foreach (var v in r.Elements("v"))
                {
                    if (!pick.FeatureEnabled(v)) continue;
                    string name = TableAttr.Str(v, "name") ?? "";
                    if (name.Length == 0) continue;
                    var value = new Value { Name = name };
                    TableAttr.Int(v, "value", ref value.Amount);
                    if (rank.Formula) TableAttr.UInt(v, "luaIndex", ref value.LuaIndex);
                    else if (value.Amount == 0) continue;
                    rank.Values.Add(value);
                }
                if (!map.TryGetValue(code, out var list)) map[code] = list = new();
                list.Add(rank);
            }
        }
        return map;
    }

    /// <summary>
    /// CItemOptionTable::FindConstantOption (0x1405f5ee0, itemoptiondata_3.cpp:482): the last rank of the code whose grade
    /// is not above <paramref name="rarity"/>; null when none (or no ranks). A rank without a grade (0) applies at every
    /// rarity.
    /// </summary>
    public static Rank Find(List<Rank> ranks, int rarity)
    {
        Rank found = null;
        if (ranks == null) return null;
        foreach (var r in ranks)
            if (r.Grade <= rarity) found = r;
        return found;
    }
}
