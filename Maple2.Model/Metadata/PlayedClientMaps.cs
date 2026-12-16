using System.Globalization;
using System.Xml;

namespace Maple2.Model.Metadata;

// The maps the played client cannot load, read from that client's own field table (table/fielddata.xml):
// a pack built for a client version keeps a row for every map id but empties the rows of maps that version
// does not have, so the row has no environment with an xblock name. The client is sent a map by id only
// (RequestFieldEnter) and looks the xblock up in this table; with an empty row it loads nothing and hangs.
public static class PlayedClientMaps {
    public const string FieldTable = "table/fielddata.xml";
    public const float DefaultCameraHAngle = 45f;

    // The ids of the rows without an xblock name. A row counts as loadable when any of its environments
    // names an xblock. A table with no rows gives an empty set.
    public static HashSet<int> Missing(XmlDocument fieldTable) {
        var missing = new HashSet<int>();
        XmlNodeList? rows = fieldTable.SelectNodes("ms2/fieldData");
        if (rows == null) {
            return missing;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !int.TryParse(row.GetAttribute("id"), out int id)) {
                continue;
            }
            bool loadable = false;
            foreach (XmlNode xblock in row.SelectNodes("environment/xblock")!) {
                if (xblock is XmlElement element && element.GetAttribute("name").Length > 0) {
                    loadable = true;
                    break;
                }
            }
            if (!loadable) {
                missing.Add(id);
            }
        }
        return missing;
    }

    // The main types each row's skillUseDisable lists (<environment><property skillUseDisable="1,2">), as the client
    // reads them into its field mask (CFieldData::vfunc_1, fielddata.cpp:708): an empty list for a row whose
    // environment lists none. available: whether an environment's feature and locale are on; of several available
    // environments the one select keeps (the client folds them with CFeatureManager::SelectFeatureElement,
    // featuremanager.cpp:1049, through FUN_14028f8d0, commonutil.cpp:1064). A row with no available environment is
    // left out.
    public static Dictionary<int, int[]> SkillUseDisable(XmlDocument fieldTable, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) {
        var lists = new Dictionary<int, int[]>();
        XmlNodeList? rows = fieldTable.SelectNodes("ms2/fieldData");
        if (rows == null) {
            return lists;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !int.TryParse(row.GetAttribute("id"), out int id)) {
                continue;
            }
            XmlElement? environment = Selected(row, available, select);
            if (environment == null) {
                continue;
            }
            string list = environment.ChildNodes.OfType<XmlElement>().FirstOrDefault(child => child.Name == "property")?.GetAttribute("skillUseDisable") ?? "";
            lists[id] = list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(text => int.TryParse(text, out int type) ? type : -1).Where(type => type >= 0).ToArray();
        }
        return lists;
    }

    // Whether each row's skills with an EP cost may be cast (<environment><ui useEPSkill="0">), as the client reads it
    // (CFieldDataCli::vfunc_1, fielddatacli.cpp:228; 1 when the attribute is absent, fielddata.h:118) and tests it in
    // its cast check (skillslot.cpp:3111-3115). Of several available environments the one select keeps, as for
    // SkillUseDisable. A row with no available environment is left out.
    public static Dictionary<int, bool> UseEpSkill(XmlDocument fieldTable, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) =>
        UiFlags(fieldTable, "useEPSkill", available, select);

    // Whether each row allows a ride (<environment><ui useRidee="0">), read like UseEpSkill: the client's
    // CFieldDataCli::vfunc_1 (fielddatacli.cpp:229) reads useRidee into m_nUseRidee, 1 when the attribute is absent
    // (fielddata.cpp:549), and the ride use check tests it for the current field. The data pack's map xml has 0 where
    // the client's row has no attribute (00000001 to 00000015, 00000017, 00000018, 00000020 to 00000027, 00001001, 00009051 to 00009054, 00009071 to 00009073, 02000064), so the
    // pack's flag refused rides the client offers.
    public static Dictionary<int, bool> UseRidee(XmlDocument fieldTable, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) =>
        UiFlags(fieldTable, "useRidee", available, select);

    // The camera horizontal angle (<environment><camera hangle="...">) of each row's selected environment, as the
    // client reads it (CFieldData::CFieldData default 45f, commonfiles/fielddata.cpp:558; CFieldData::vfunc_1, :733;
    // CFieldDataCli::vfunc_1, client/ms2/fielddatacli.cpp:262). Missing or non-numeric keeps DefaultCameraHAngle (45).
    // A row with no available environment is left out.
    public static Dictionary<int, float> CameraHAngle(XmlDocument fieldTable, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) {
        var angles = new Dictionary<int, float>();
        XmlNodeList? rows = fieldTable.SelectNodes("ms2/fieldData");
        if (rows == null) {
            return angles;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !int.TryParse(row.GetAttribute("id"), out int id)) {
                continue;
            }
            XmlElement? environment = Selected(row, available, select);
            if (environment == null) {
                continue;
            }
            string raw = environment.ChildNodes.OfType<XmlElement>().FirstOrDefault(child => child.Name == "camera")?.GetAttribute("hangle") ?? "";
            angles[id] = float.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out float angle) ? angle : DefaultCameraHAngle;
        }
        return angles;
    }

    // The 0/1 attribute <paramref name="attribute"/> of each row's selected environment <ui> (QueryIntAttribute: a
    // missing or non-numeric value keeps the default 1).
    private static Dictionary<int, bool> UiFlags(XmlDocument fieldTable, string attribute, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) {
        var flags = new Dictionary<int, bool>();
        XmlNodeList? rows = fieldTable.SelectNodes("ms2/fieldData");
        if (rows == null) {
            return flags;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !int.TryParse(row.GetAttribute("id"), out int id)) {
                continue;
            }
            XmlElement? environment = Selected(row, available, select);
            if (environment == null) {
                continue;
            }
            string flag = environment.ChildNodes.OfType<XmlElement>().FirstOrDefault(child => child.Name == "ui")?.GetAttribute(attribute) ?? "";
            flags[id] = !int.TryParse(flag, out int value) || value != 0;
        }
        return flags;
    }

    // The environment the client keeps of each row (Selected); a row with none available is left out.
    public static Dictionary<int, XmlElement> Environments(XmlDocument fieldTable, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) {
        var environments = new Dictionary<int, XmlElement>();
        XmlNodeList? rows = fieldTable.SelectNodes("ms2/fieldData");
        if (rows == null) {
            return environments;
        }
        foreach (XmlNode node in rows) {
            if (node is not XmlElement row || !int.TryParse(row.GetAttribute("id"), out int id)) {
                continue;
            }
            XmlElement? environment = Selected(row, available, select);
            if (environment != null) {
                environments[id] = environment;
            }
        }
        return environments;
    }

    // The available environment of a row the client keeps: the fold of select over them in row order; null when none is available.
    private static XmlElement? Selected(XmlElement row, Func<XmlElement, bool> available, Func<XmlElement, XmlElement, XmlElement> select) {
        XmlElement? selected = null;
        foreach (XmlElement environment in row.ChildNodes.OfType<XmlElement>().Where(child => child.Name == "environment" && available(child))) {
            selected = selected == null ? environment : select(selected, environment);
        }
        return selected;
    }

    // The ids of all rows, loadable or not.
    public static HashSet<int> Rows(XmlDocument fieldTable) {
        var ids = new HashSet<int>();
        XmlNodeList? rows = fieldTable.SelectNodes("ms2/fieldData");
        if (rows == null) {
            return ids;
        }
        foreach (XmlNode node in rows) {
            if (node is XmlElement row && int.TryParse(row.GetAttribute("id"), out int id)) {
                ids.Add(id);
            }
        }
        return ids;
    }

    // Whether the played client lacks a map: its row is empty, or the table has no row for it at all (the
    // client finds nothing to load either way). A table without any row says nothing about any map.
    public static bool Lacks(HashSet<int> rows, HashSet<int> missing, int mapId) {
        return rows.Count > 0 && (missing.Contains(mapId) || !rows.Contains(mapId));
    }
}
