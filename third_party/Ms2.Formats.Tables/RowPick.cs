using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// How the client's table loaders pick data rows by locale and feature (commonutil.cpp), over a data set given as its
/// locale and feature levels: IsElementAvailable (commonutil.cpp:1047) keeps a row whose locale is the client's (or none)
/// and whose feature is enabled (or none); CFeatureManager::SelectFeatureElement (0x14036e160) folds two available rows of
/// one key: the higher feature level wins (equal levels: the greater name), and for the same feature the row of the
/// client's locale wins over one without. The folder this file is in reads nothing but System.Xml.Linq, so a project that
/// does not use the rest of Ms2.Formats can take it as it is.
/// </summary>
public sealed class RowPick
{
    readonly string locale;
    readonly Func<string, bool> enabled;
    readonly Func<string, int> level;

    /// <param name="locale">The client's locale ("KR", "NA", ...), compared as the data writes it.</param>
    /// <param name="enabled">Whether a feature name is enabled; never asked for "".</param>
    /// <param name="level">A feature's level (0 when off or unknown); "" is asked too.</param>
    public RowPick(string locale, Func<string, bool> enabled, Func<string, int> level)
    {
        this.locale = locale ?? "";
        this.enabled = enabled ?? (_ => true);
        this.level = level ?? (_ => 0);
    }

    /// <summary>Every row available, no locale (tests and dumps).</summary>
    public static readonly RowPick All = new RowPick("", null, null);

    public static string Locale(XElement e) => (string)e.Attribute("locale") ?? "";
    public static string Feature(XElement e) => (string)e.Attribute("feature") ?? "";

    /// <summary>IsElementAvailable (0x14028f710, commonutil.cpp:1047): the client's locale or none, and an enabled feature
    /// or none. The locale compare is exact (CString !=), so "kr" is not "KR".</summary>
    public bool Available(XElement e)
    {
        if (this == All) return true;
        string l = Locale(e), f = Feature(e);
        return (l == "" || string.Equals(l, locale, StringComparison.Ordinal)) && (f == "" || enabled(f));
    }

    /// <summary>IsElementFeatureEnabled (0x14028f650): no feature or an enabled one, whatever the locale (FUN_14028f5d0's test).</summary>
    public bool FeatureEnabled(XElement e)
    {
        if (this == All) return true;
        string f = Feature(e);
        return f == "" || enabled(f);
    }

    /// <summary>CFeatureManager::SelectFeatureElement: <paramref name="a"/> (the kept row) or <paramref name="b"/>.</summary>
    public XElement Select(XElement a, XElement b)
    {
        string fa = Feature(a), fb = Feature(b);
        if (fa != fb)
        {
            int la = level(fa), lb = level(fb);
            bool aWins = la > lb || (la == lb && string.CompareOrdinal(fa, fb) > 0);   // SelectHigherLevelFeatureName
            return aWins ? a : b;
        }
        string xa = Locale(a), xb = Locale(b);
        if (xa != xb)
        {
            // FUN_14036dfa0: the client's locale (an exact compare), else the empty one, else A
            if (string.Equals(xa, locale, StringComparison.Ordinal)) return a;
            if (string.Equals(xb, locale, StringComparison.Ordinal)) return b;
            if (xa == "") return a;
            if (xb == "") return b;
        }
        return a;
    }

    /// <summary>
    /// FUN_14028faa0 (commonutil.cpp:1748): the available <paramref name="child"/> rows of <paramref name="parent"/>, one per
    /// value of <paramref name="keyAttr"/>; a later row replaces the kept one when <see cref="Select"/> picks it and takes
    /// its place in the order (the rows come in order of the kept rows' positions among the available ones).
    /// </summary>
    public List<XElement> Collect(XElement parent, string child, string keyAttr)
    {
        var byKey = new Dictionary<string, (int Index, XElement Row)>();
        int index = 0;
        foreach (var e in parent.Elements(child))
        {
            if (!Available(e)) continue;
            ++index;
            string key = (string)e.Attribute(keyAttr) ?? "";
            if (byKey.TryGetValue(key, out var kept))
            {
                if (Select(kept.Row, e) == e) byKey[key] = (index, e);
            }
            else byKey[key] = (index, e);
        }
        return byKey.Values.OrderBy(v => v.Index).Select(v => v.Row).ToList();
    }

    /// <summary>The &lt;ms2&gt; root of a table file's text; null for no text or another root (the loaders log and read no rows).</summary>
    public static XElement Ms2Root(string xml)
    {
        if (string.IsNullOrEmpty(xml)) return null;
        var root = XDocument.Parse(xml).Root;
        return root is { Name.LocalName: "ms2" } ? root : null;
    }
}

/// <summary>
/// XmlGetAttr (tinyxmlhelper.cpp 60-230), the subset the tables here read: TinyXML 2.6's Query*Attribute, the target left as
/// it is when the attribute is missing or does not parse. Integers take sscanf "%d" (a leading number; none fails), unsigned
/// targets the int cast, 64-bit ones _atoi64; bools true/yes/1 and false/no/0 in any case. The same rules as the
/// XmlAttr of Ms2.Formats.World.
/// </summary>
static class TableAttr
{
    public static string Str(XElement e, string name) => (string)e.Attribute(name);

    public static bool ScanInt(string s, out int v)
    {
        v = 0;
        if (s == null) return false;
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        bool neg = false;
        if (i < s.Length && (s[i] == '-' || s[i] == '+')) neg = s[i++] == '-';
        int start = i;
        long r = 0;
        for (; i < s.Length && s[i] >= '0' && s[i] <= '9'; i++) r = unchecked(r * 10 + (s[i] - '0'));
        if (i == start) return false;
        v = unchecked((int)(neg ? -r : r));
        return true;
    }

    public static void Int(XElement e, string name, ref int v) { if (ScanInt(Str(e, name), out var x)) v = x; }
    public static void UInt(XElement e, string name, ref uint v) { if (ScanInt(Str(e, name), out var x)) v = unchecked((uint)x); }

    /// <summary>_atoi64: the leading number, 0 without one, for any present attribute.</summary>
    public static void Long(XElement e, string name, ref long v)
    {
        string s = Str(e, name);
        if (s == null) return;
        int i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        bool neg = false;
        if (i < s.Length && (s[i] == '-' || s[i] == '+')) neg = s[i++] == '-';
        long r = 0;
        for (; i < s.Length && s[i] >= '0' && s[i] <= '9'; i++) r = unchecked(r * 10 + (s[i] - '0'));
        v = neg ? -r : r;
    }

    public static void Bool(XElement e, string name, ref bool v)
    {
        string s = Str(e, name);
        if (string.IsNullOrEmpty(s)) return;
        if (s.Equals("true", StringComparison.OrdinalIgnoreCase) || s.Equals("yes", StringComparison.OrdinalIgnoreCase) || s == "1") v = true;
        else if (s.Equals("false", StringComparison.OrdinalIgnoreCase) || s.Equals("no", StringComparison.OrdinalIgnoreCase) || s == "0") v = false;
    }

    /// <summary>A number of a split text part (strtoul-like): the leading number, 0 without one.</summary>
    public static uint Number(string s) => ScanInt(s, out var v) ? unchecked((uint)v) : 0;

    /// <summary>XmlSplitImpl(text, array, ","): the non-empty comma parts as numbers.</summary>
    public static List<uint> UIntList(XElement e, string name)
    {
        var list = new List<uint>();
        string s = Str(e, name);
        if (s == null) return list;
        foreach (var t in s.Split(',', StringSplitOptions.RemoveEmptyEntries)) list.Add(Number(t.Trim()));
        return list;
    }
}
