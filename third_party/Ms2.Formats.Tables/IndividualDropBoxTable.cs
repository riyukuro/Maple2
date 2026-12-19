using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/individualItemDrop_Final.xml as ItemDropTable::LoadIndividualBoxes (0x1402ed0a0, itemdroptable.cpp:1530) reads it.
/// The &lt;dropBox&gt; rows are the ones whose feature is enabled (FUN_14028f5d0: no locale test at the box), each read by
/// ItemDropIndividualBox::Load (0x1402e8f80): its available &lt;group&gt;s (IsElementAvailable) that load, none = no box.
/// ItemDropIndividualGroup::Load (0x1402e8a20, :808) reads the group's columns and its available &lt;v&gt; rows, none = no
/// group; a dropCount list of two or more counts needs as many dropCountProbability values, else no group. Each row is read
/// by ItemDropDataIndividual::Load (0x1402e78f0, :509) over ItemDropData::Load (0x1402e6d60, :210); the group keeps a row
/// whatever that returns (an itemID or weight of 0 included). The client inserts the boxes into a map by id from a
/// parallel loop, so of two boxes with one id either may stay; the first in file order is kept here and the id listed in
/// <see cref="Result.Duplicates"/>.
/// <para>A played client's copy is a display copy: it lists what a box holds and the result of each row (counts, rank,
/// enchant level, socket data, tooltip, tradable and gacha flags, the second item), and the roll columns the server uses
/// (weight, job weights, dropCount, grade, smartDropRate as a percent, ...) are commonly left out, so they read as the
/// loader's defaults. <see cref="Row.Attributes"/> and <see cref="Group.Attributes"/> name what the row wrote.</para>
/// </summary>
public static class IndividualDropBoxTable
{
    public sealed class Row
    {
        public uint ItemId, ItemId2;
        /// <summary>m_weight, 1 when the row has none (itemdroptable.h, ItemDropData +0x20).</summary>
        public uint Weight = 1;
        public int UiItemRank;
        public bool AssistBonus, ConstraintsQuest;
        public int EnchantLevel;
        public uint SocketDataId;
        public bool TradableCountDeduction, RePackingLimitCountDeduction, DisableBreak, IsBindCharacter;
        public bool ShowIconOnGachaUI = true;
        /// <summary>minCount (1 when absent) and maxCount (at least minCount).</summary>
        public uint MinCount = 1, MaxCount = 1;
        public List<uint> MapDependency = new(), Grade = new(), GradeProbability = new();
        public uint ProperJobWeight, ImProperJobWeight;
        public bool IsAnnounce;
        public int ShowTooltip;
        /// <summary>The attribute names the row wrote, in order (locale and feature included).</summary>
        public List<string> Attributes = new();
    }

    public sealed class Group
    {
        public uint DropGroupId, SmartDropRate, DropGroupMinLevel;
        public bool IsApplySmartGenderDrop, ServerDrop;
        /// <summary>m_dropCount as registered: (weight, count) pairs; (1, 1) without a dropCount.</summary>
        public List<(uint Weight, uint Count)> DropCount = new();
        public List<Row> Rows = new();
        public List<string> Attributes = new();
    }

    public sealed class Box
    {
        public uint DropBoxId, ProbVer;
        public List<Group> Groups = new();
    }

    public sealed class Result
    {
        /// <summary>The boxes by dropBoxID (the client's map order).</summary>
        public SortedDictionary<int, Box> Boxes = new();
        /// <summary>Ids of a second box of one id ("Duplicate IndividualDropID" in the client's log).</summary>
        public List<int> Duplicates = new();
    }

    /// <summary>The table read from its &lt;ms2&gt; root; no boxes when <paramref name="root"/> is null.</summary>
    public static Result Read(XElement root, RowPick pick)
    {
        var result = new Result();
        if (root == null) return result;
        foreach (var e in root.Elements("dropBox"))
        {
            if (!pick.FeatureEnabled(e)) continue;
            var box = ReadBox(e, pick);
            if (box == null) continue;
            int id = unchecked((int)box.DropBoxId);
            if (!result.Boxes.TryAdd(id, box)) result.Duplicates.Add(id);
        }
        return result;
    }

    static Box ReadBox(XElement e, RowPick pick)
    {
        var box = new Box();
        TableAttr.UInt(e, "dropBoxID", ref box.DropBoxId);
        TableAttr.UInt(e, "probVer", ref box.ProbVer);
        foreach (var g in e.Elements("group"))
        {
            if (!pick.Available(g)) continue;
            var group = ReadGroup(g, pick);
            if (group != null) box.Groups.Add(group);
        }
        return box.Groups.Count == 0 ? null : box;
    }

    static Group ReadGroup(XElement e, RowPick pick)
    {
        var group = new Group { Attributes = Names(e) };
        TableAttr.UInt(e, "dropGroupID", ref group.DropGroupId);
        TableAttr.UInt(e, "smartDropRate", ref group.SmartDropRate);
        TableAttr.Bool(e, "isApplySmartGenderDrop", ref group.IsApplySmartGenderDrop);
        TableAttr.UInt(e, "dropGroupMinLevel", ref group.DropGroupMinLevel);
        TableAttr.Bool(e, "serverDrop", ref group.ServerDrop);
        var counts = TableAttr.UIntList(e, "dropCount");
        var probabilities = TableAttr.UIntList(e, "dropCountProbability");
        if (counts.Count == 0) group.DropCount.Add((1, 1));
        else if (counts.Count == 1) group.DropCount.Add((1, counts[0]));
        else
        {
            if (counts.Count != probabilities.Count) return null;
            for (int i = 0; i < counts.Count; i++) group.DropCount.Add((probabilities[i], counts[i]));
        }
        foreach (var v in e.Elements("v"))
        {
            if (!pick.Available(v)) continue;
            group.Rows.Add(ReadRow(v));
        }
        return group.Rows.Count == 0 ? null : group;
    }

    static Row ReadRow(XElement e)
    {
        var r = new Row { Attributes = Names(e) };
        TableAttr.UInt(e, "itemID", ref r.ItemId);
        TableAttr.UInt(e, "itemID2", ref r.ItemId2);
        TableAttr.UInt(e, "weight", ref r.Weight);
        TableAttr.Int(e, "uiItemRank", ref r.UiItemRank);
        TableAttr.Bool(e, "assistBonus", ref r.AssistBonus);
        TableAttr.Bool(e, "constraintsQuest", ref r.ConstraintsQuest);
        TableAttr.Int(e, "enchantLevel", ref r.EnchantLevel);
        TableAttr.UInt(e, "socketDataID", ref r.SocketDataId);
        TableAttr.Bool(e, "tradableCountDeduction", ref r.TradableCountDeduction);
        TableAttr.Bool(e, "rePackingLimitCountDeduction", ref r.RePackingLimitCountDeduction);
        TableAttr.Bool(e, "disableBreak", ref r.DisableBreak);
        TableAttr.Bool(e, "isBindCharacter", ref r.IsBindCharacter);
        TableAttr.Bool(e, "showIconOnGachaUI", ref r.ShowIconOnGachaUI);
        uint min = 1, max = 0;
        TableAttr.UInt(e, "minCount", ref min);
        TableAttr.UInt(e, "maxCount", ref max);
        r.MinCount = min;
        r.MaxCount = Math.Max(min, max);
        r.MapDependency = TableAttr.UIntList(e, "mapDependency");
        r.Grade = TableAttr.UIntList(e, "grade");
        r.GradeProbability = TableAttr.UIntList(e, "gradeProbability");
        TableAttr.UInt(e, "properJobWeight", ref r.ProperJobWeight);
        TableAttr.UInt(e, "imProperJobWeight", ref r.ImProperJobWeight);
        TableAttr.Bool(e, "isAnnounce", ref r.IsAnnounce);
        TableAttr.Int(e, "showTooltip", ref r.ShowTooltip);
        return r;
    }

    static List<string> Names(XElement e) => e.Attributes().Select(a => a.Name.LocalName).ToList();
}
