using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/itemenchanttransform.xml as CItemEnchantTransformTable::LoadItemEnchantTransform (0x140591630,
/// itemenchanttransformtable.cpp:97) reads it: every available &lt;transform&gt; row (IsElementAvailable, no feature fold).
/// The client stops the whole load (returns 0, the table stays uninitialised) at a row with inputRank 0, no inputSlot, no
/// inputItemId or an output1 id, rank or count of 0; output2 counts only with all three non-zero. It keys each row by
/// every item id x slot with its rank, limit level and enchant level (MakeKey, 0x140592090), a later row replacing.
/// </summary>
public static class EnchantTransformTable
{
    public struct Output
    {
        public uint Id, Rank, Count;
    }

    public sealed class Row
    {
        public uint InputRank, InputLimitLevel, InputEnchantLevel;
        public List<uint> InputSlots = new(), InputItemIds = new();
        public long NeedMeso;
        public List<Output> Outputs = new();
    }

    public sealed class Result
    {
        /// <summary>The rows in file order, up to the row that stopped the load.</summary>
        public List<Row> Rows = new();
        /// <summary>False when a row stopped the load (or there is no &lt;ms2&gt; root): the client has no table then.</summary>
        public bool Loaded;
        /// <summary>The 0-based index among the available rows of the row that stopped the load; -1 when none did.</summary>
        public int FailedRow = -1;
    }

    public static Result Read(XElement root, RowPick pick)
    {
        var result = new Result();
        if (root == null) return result;
        int index = -1;
        foreach (var e in root.Elements("transform"))
        {
            if (!pick.Available(e)) continue;
            ++index;
            var r = new Row();
            TableAttr.UInt(e, "inputRank", ref r.InputRank);
            TableAttr.UInt(e, "inputLimitLevel", ref r.InputLimitLevel);
            TableAttr.UInt(e, "inputEnchantLevel", ref r.InputEnchantLevel);
            r.InputSlots = TableAttr.UIntList(e, "inputSlot");
            r.InputItemIds = TableAttr.UIntList(e, "inputItemId");
            TableAttr.Long(e, "needMeso", ref r.NeedMeso);
            var o1 = Out(e, 1);
            if (r.InputRank == 0 || r.InputSlots.Count == 0 || r.InputItemIds.Count == 0 || o1.Id == 0 || o1.Rank == 0 || o1.Count == 0)
            {
                result.FailedRow = index;
                return result;
            }
            r.Outputs.Add(o1);
            var o2 = Out(e, 2);
            if (o2.Id != 0 && o2.Rank != 0 && o2.Count != 0) r.Outputs.Add(o2);
            result.Rows.Add(r);
        }
        result.Loaded = true;
        return result;
    }

    static Output Out(XElement e, int n)
    {
        var o = new Output();
        TableAttr.UInt(e, $"output{n}Id", ref o.Id);
        TableAttr.UInt(e, $"output{n}Rank", ref o.Rank);
        TableAttr.UInt(e, $"output{n}Count", ref o.Count);
        return o;
    }
}
