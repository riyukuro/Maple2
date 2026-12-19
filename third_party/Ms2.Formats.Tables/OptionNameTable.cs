using System.Xml.Linq;

namespace Ms2.Formats.Tables;

/// <summary>
/// The option names of the client's stats (table/statstringtable.xml, LoadStatDefinitions stat.cpp:180, ids below 0x23)
/// and special abilities (table/specialabilitystringtable.xml, LoadSpecialAbilityStringTable specialability.cpp:131, ids
/// below 0xcf): every &lt;key id option&gt; with an id in range, a later key of an id replacing an earlier one, no
/// feature or locale test. The item option tables name their values by these options.
/// </summary>
public static class OptionNameTable
{
    public const int StatCount = 0x23;
    public const int SpecialCount = 0xcf;

    /// <summary>The option name of each id below <paramref name="slots"/> (null for an id without a key); all null when
    /// <paramref name="root"/> is null.</summary>
    public static string[] Read(XElement root, int slots)
    {
        var names = new string[slots];
        if (root == null) return names;
        foreach (var e in root.Elements("key"))
        {
            int id = -1;
            TableAttr.Int(e, "id", ref id);
            if ((uint)id >= (uint)slots) continue;
            names[id] = TableAttr.Str(e, "option") ?? "";
        }
        return names;
    }

    /// <summary>FindStatByName (stat.cpp) and FindSpecialByName (specialability.cpp): the lowest id whose option name
    /// equals <paramref name="name"/> without case; -1 when none (the special lookup's 0 for none is the caller's).</summary>
    public static int Find(string[] names, string name)
    {
        if (names == null || name == null) return -1;
        for (int i = 0; i < names.Length; i++)
            if (names[i] != null && string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }
}
