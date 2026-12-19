using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/itemoptionvariation.xml as the client reads it (ItemOptionVariationData, itemoptiondata_2.cpp:1633): every
/// &lt;option id highStat&gt; with no feature or locale test, the first option of an id kept (std::map insert), and its
/// &lt;v stat weight&gt; values in file order (weight 1 when missing; a weight below 1 is never rolled).
/// </summary>
public static class ItemOptionVariationTable
{
    public sealed class Row
    {
        public int Id;
        public int HighStat;
        public List<(int Stat, uint Weight)> Values = new();
        public uint TotalWeight;
    }

    public static Dictionary<int, Row> Read(XElement root)
    {
        var map = new Dictionary<int, Row>();
        if (root == null) return map;
        foreach (var e in root.Elements("option"))
        {
            var row = new Row();
            TableAttr.Int(e, "id", ref row.Id);
            if (map.ContainsKey(row.Id)) continue;
            TableAttr.Int(e, "highStat", ref row.HighStat);
            foreach (var v in e.Elements("v"))
            {
                int stat = 0, weight = 1;
                TableAttr.Int(v, "stat", ref stat);
                TableAttr.Int(v, "weight", ref weight);
                uint w = unchecked((uint)weight);
                row.Values.Add((stat, w));
                if (w >= 1) row.TotalWeight += w;
            }
            map[row.Id] = row;
        }
        return map;
    }

    /// <summary>CItemOptionTable::RollVariation (0x1405f6190, itemoptiondata_3.cpp:522; FUN_1405d3a90,
    /// itemoptiondata_2.cpp:1667): a value by weight, 0 for a row without weight.</summary>
    public static int Roll(Row r, Func<uint> next)
    {
        if (r == null || r.TotalWeight == 0) return 0;
        uint roll = next() % r.TotalWeight + 1, cum = 0;
        foreach (var (stat, w) in r.Values)
        {
            if (w < 1) continue;
            cum += w;
            if (cum >= roll) return stat;
        }
        return 0;
    }
}
