using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// table/itemexchangescrolltable.xml as CItemExchangeScrollTable::Load (0x1405951f0, itemexchangescrolltable.cpp:88) reads
/// it: every available &lt;exchange&gt; row (IsElementAvailable, no feature fold), stored by id with SetAt, so a later
/// available row of an id replaces the earlier one. Defaults are CExchangeItemInfo's (0x140595ac0) and
/// Unk_ExchangeItemRef's (0x140595b80): all 0.
/// </summary>
public static class ExchangeScrollTable
{
    /// <summary>Parse_14021a270 (commonenum.cpp): the row types; any other name is 0.</summary>
    public enum Kind { None = 0, Exchange = 1, Upgrade = 2, Trading = 3 }

    public struct ItemRef
    {
        public uint Id;
        /// <summary>Unk_ReadRank (0x14015f500): XmlQuery int, kept 0 when missing or not a number.</summary>
        public int Rank;
        public int Count;
    }

    /// <summary>One "id[:tag],rank,count" of &lt;require&gt;&lt;item id=&gt; (CIngredientContainer::FUN_14026b9d0, 0x14026b9d0).</summary>
    public struct Ingredient
    {
        public uint Id;
        /// <summary>The tag name after ':' (the client turns it into the item tag id); null when none.</summary>
        public string Tag;
        /// <summary>The middle part as written: the client's loader skips it (it reads the id, the tag and the count only).</summary>
        public string Rank;
        public uint Count;
    }

    public sealed class Row
    {
        public int Id;
        public Kind Type;
        public int MaxGrade;
        public int TradableCountDeduction;
        /// <summary>&lt;receipe&gt;, &lt;exchange&gt;, &lt;requireEquip&gt; (null when the row has none).</summary>
        public ItemRef? Recipe, Exchange, RequireEquip;
        public long Meso;
        public List<Ingredient> Require = new();
        /// <summary>The row's feature and locale attributes ("" when none), for dumps.</summary>
        public string Feature = "", Locale = "";
    }

    /// <summary>Parse_14021a270 (commonenum.cpp:712): CompareNoCase, so "Exchange" is an exchange too.</summary>
    public static Kind ParseKind(string s) =>
        s.Equals("exchange", StringComparison.OrdinalIgnoreCase) ? Kind.Exchange
        : s.Equals("upgrade", StringComparison.OrdinalIgnoreCase) ? Kind.Upgrade
        : s.Equals("trading", StringComparison.OrdinalIgnoreCase) ? Kind.Trading
        : Kind.None;

    /// <summary>The rows by id, in the order an id was first stored; empty when <paramref name="root"/> is null.</summary>
    public static Dictionary<int, Row> Read(XElement root, RowPick pick)
    {
        var map = new Dictionary<int, Row>();
        if (root == null) return map;
        foreach (var e in root.Elements("exchange"))
        {
            if (!pick.Available(e)) continue;
            var r = new Row { Feature = RowPick.Feature(e), Locale = RowPick.Locale(e) };
            TableAttr.Int(e, "id", ref r.Id);
            if (TableAttr.Str(e, "type") is { } type) r.Type = ParseKind(type);
            TableAttr.Int(e, "maxGrade", ref r.MaxGrade);
            TableAttr.Int(e, "tradableCountDeduction", ref r.TradableCountDeduction);
            r.Recipe = Ref(e.Element("receipe"));
            r.Exchange = Ref(e.Element("exchange"));
            r.RequireEquip = Ref(e.Element("requireEquip"));
            if (e.Element("require") is { } require)
            {
                TableAttr.Long(require, "meso", ref r.Meso);
                foreach (var item in require.Elements("item"))
                    if (ParseIngredient(TableAttr.Str(item, "id") ?? "") is { } ing) r.Require.Add(ing);
            }
            map[r.Id] = r;
        }
        return map;
    }

    static ItemRef? Ref(XElement e)
    {
        if (e == null) return null;
        var r = new ItemRef();
        TableAttr.UInt(e, "id", ref r.Id);
        TableAttr.Int(e, "rank", ref r.Rank);
        TableAttr.Int(e, "count", ref r.Count);
        return r;
    }

    /// <summary>FUN_14026b9d0: exactly three ','-parts (CString::Tokenize, empty parts skipped), else none; the first split by
    /// ':' into the id and a tag; the third the count; none when the id is 0.</summary>
    public static Ingredient? ParseIngredient(string text)
    {
        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 3) return null;
        var sub = parts[0].Split(':', StringSplitOptions.RemoveEmptyEntries);
        var ing = new Ingredient { Rank = parts[1], Count = TableAttr.Number(parts[2]) };
        if (sub.Length > 0) ing.Id = TableAttr.Number(sub[0]);
        if (sub.Length > 1) ing.Tag = sub[1];
        return ing.Id != 0 ? ing : null;
    }
}
