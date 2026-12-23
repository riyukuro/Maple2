using System.Globalization;
using System.Xml;
using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

// What the played client's own additional effect data (additional/<nnn>.xml) says of an effect's invoke effect and
// its effect group, where the server's data pack says something else. The client reads, per level, the
// <InvokeEffect effectID effectGroupID skillID skillGroupID types values rates> row, and files each effect under the
// groupIDs of its first level's <Basic> (SkillDataTableCli::LoadAdditionalFile, skilldatatablecli.cpp:362;
// AdditionalData::GetFirstLevelGroupIDs). The data pack differs:
// - its invoke types for skills are 1, 2 and 56 where the client's are 1001-1004 (mapped back in ClientType);
// - 264 of its skill damage rows and 86 of its dot damage, healing and duration rows have other values (10100241: a rate of 0.03 where the
//   client has 0.23), and its type 38 and 40 rows have no value (90050806: 0 where the client has 20);
// - its 24 duration rows of the client's type 4 (milliseconds) are type 3 with half the time (10400281: 5000, 10000);
// - its <BasicProperty group> is not the client's groupIDs (0, or another group: 10900222 has 10900062 for the
//   client's 10900241), so an invoke on an effect group never matched.
public static class PlayedClientAdditionalEffects {
    public const string AdditionalFolder = "additional/";

    // GroupId: the first level's groupIDs. Levels: every level the client has, with its invoke effect or null.
    // SkillUseDisable: every level's <Motion skillUseDisable> mask, 0 where the level has none (the client's
    // m_motion.m_nSkillUseDisable, summed over the enabled buffs by AdditionalCliList::FUN_140972a00). Hide: every
    // level's <Motion hide> as a flag, false where the level has none (m_motion.m_nHide, additionalactionadditional.cpp:1100).
    // Scale: every level's <Motion scale>, 0 where the level has none (m_motion.m_fScale).
    // KeepEffect: every level's <Motion keepEffect> name, null where the level has none (m_motion.m_strKeepEffect).
    // RemoveRecharge: each level's <RemoveRechargingCount skillID count>. SpecialAbilities: each level's
    // <SpecialAbility><v type value/></SpecialAbility> rows, one value per type, the last nonzero one, as the client
    // keeps them (AdditionalData's level load, additionalactionadditional.cpp:1227; turned into server stats by the
    // ingest's ClientSpecialAbility); a level without the element has none. Effect and Rows: the <additional> row and
    // each level's <level> row, which the ingest maps for an effect the data pack does not have. SkillSet: each level's
    // <Basic skillSetID>, 0 where the level has none (m_nSkillSetID, the set AdditionalCliList::Add gives the holder,
    // additionalcli_2.cpp:208-215). OnlyEnabledBuffs: every level's <Condition checkActivateBuff> as a flag, false where
    // the level has none (m_bCheckActivateBuff, additionalactionadditional.cpp:1597).
    public sealed record Entry(int GroupId, Dictionary<short, AdditionalEffectMetadataInvokeEffect?> Levels) {
        public Dictionary<short, int> SkillUseDisable { get; init; } = [];
        public Dictionary<short, bool> Hide { get; init; } = [];
        public Dictionary<short, float> Scale { get; init; } = [];
        public Dictionary<short, string?> KeepEffect { get; init; } = [];
        public Dictionary<short, AdditionalEffectMetadataUpdate.RemoveRechargeUses> RemoveRecharge { get; init; } = [];
        public Dictionary<short, Dictionary<string, int>> SpecialAbilities { get; init; } = [];
        public XmlElement? Effect { get; init; }
        public Dictionary<short, XmlElement> Rows { get; init; } = [];
        public Dictionary<short, int> SkillSet { get; init; } = [];
        public Dictionary<short, bool> OnlyEnabledBuffs { get; init; } = [];
    }

    public static bool IsAdditionalFile(string name) => name.StartsWith(AdditionalFolder, StringComparison.OrdinalIgnoreCase);

    // available: whether a <level> row is on (AdditionalData::Load, additionalactionadditional.cpp:714, skips a level
    // whose feature or locale is off before it reads the level, so the first level is the first one on).
    public static Dictionary<int, Entry> Read(IEnumerable<XmlDocument> files, Func<XmlElement, bool> available) {
        var entries = new Dictionary<int, Entry>();
        foreach (XmlDocument file in files) {
            XmlNodeList? effects = file.SelectNodes("ms2/additional");
            if (effects == null) {
                continue;
            }
            foreach (XmlNode node in effects) {
                if (node is not XmlElement effect || !int.TryParse(effect.GetAttribute("id"), out int id) || id == 0) {
                    continue;
                }
                // A later row of the same id replaces the earlier one, as the client's load does.
                var levels = new Dictionary<short, AdditionalEffectMetadataInvokeEffect?>();
                var useDisable = new Dictionary<short, int>();
                var hide = new Dictionary<short, bool>();
                var scale = new Dictionary<short, float>();
                var keepEffect = new Dictionary<short, string?>();
                var removeRecharge = new Dictionary<short, AdditionalEffectMetadataUpdate.RemoveRechargeUses>();
                var specialAbilities = new Dictionary<short, Dictionary<string, int>>();
                var rows = new Dictionary<short, XmlElement>();
                var skillSet = new Dictionary<short, int>();
                var onlyEnabled = new Dictionary<short, bool>();
                int groupId = 0;
                bool first = true;
                foreach (XmlElement level in effect.ChildNodes.OfType<XmlElement>().Where(child => child.Name == "level" && available(child))) {
                    if (!short.TryParse(level.GetAttribute("level"), out short levelId)) {
                        continue;
                    }
                    if (first) {
                        groupId = Number(Child(level, "Basic"), "groupIDs");
                        first = false;
                    }
                    levels[levelId] = Invoke(Child(level, "InvokeEffect"));
                    useDisable[levelId] = Number(Child(level, "Motion"), "skillUseDisable");
                    hide[levelId] = Number(Child(level, "Motion"), "hide") != 0;
                    scale[levelId] = Numbers(Child(level, "Motion")?.GetAttribute("scale") ?? "").FirstOrDefault();
                    string keep = Child(level, "Motion")?.GetAttribute("keepEffect").Trim() ?? "";
                    keepEffect[levelId] = keep.Length > 0 ? keep : null;
                    if (Child(level, "RemoveRechargingCount") is { } remove) {
                        removeRecharge[levelId] = new AdditionalEffectMetadataUpdate.RemoveRechargeUses(Number(remove, "skillID"), Number(remove, "count"));
                    }
                    specialAbilities[levelId] = SpecialAbility(Child(level, "SpecialAbility"));
                    skillSet[levelId] = Number(Child(level, "Basic"), "skillSetID");
                    onlyEnabled[levelId] = Number(Child(level, "Condition"), "checkActivateBuff") != 0;
                    rows[levelId] = level;
                }
                entries[id] = new Entry(groupId, levels) {
                    SkillUseDisable = useDisable,
                    Hide = hide,
                    Scale = scale,
                    KeepEffect = keepEffect,
                    RemoveRecharge = removeRecharge,
                    SpecialAbilities = specialAbilities,
                    Effect = effect,
                    Rows = rows,
                    SkillSet = skillSet,
                    OnlyEnabledBuffs = onlyEnabled,
                };
            }
        }
        return entries;
    }

    // The server's number of a client invoke type: the client's skill types 1001-1004 and its millisecond duration
    // type 4 go to the server's; the others keep their number.
    public static InvokeEffectType ClientType(int type) => type switch {
        1001 or 1002 => InvokeEffectType.ReduceCooldown,
        1003 => InvokeEffectType.ReduceSpiritCost,
        1004 => InvokeEffectType.IncreaseSkillDamage,
        4 => InvokeEffectType.IncreaseEffectDuration,
        _ => (InvokeEffectType) type,
    };

    public static AdditionalEffectMetadataInvokeEffect? Invoke(XmlElement? row) {
        if (row == null) {
            return null;
        }
        int[] types = Numbers(row.GetAttribute("types")).Select(value => (int) value).ToArray();
        float[] values = Pad(Numbers(row.GetAttribute("values")), types.Length);
        float[] rates = Pad(Numbers(row.GetAttribute("rates")), types.Length);
        return new AdditionalEffectMetadataInvokeEffect(
            Types: types.Select(ClientType).ToArray(),
            Values: values,
            Rates: rates,
            EffectId: Number(row, "effectID"),
            EffectGroupId: Number(row, "effectGroupID"),
            SkillId: Number(row, "skillID"),
            SkillGroupId: Number(row, "skillGroupID"));
    }

    // The rows of a <SpecialAbility>: a zero value is skipped, a later row of a type replaces the earlier one. The
    // client matches type names case-insensitively (Unk_SANameLess, commonfiles/specialability.cpp:63), so iceDamage and icedamage are one type.
    public static Dictionary<string, int> SpecialAbility(XmlElement? element) {
        var rows = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (element == null) {
            return rows;
        }
        foreach (XmlElement row in element.ChildNodes.OfType<XmlElement>().Where(child => child.Name == "v")) {
            int value = Number(row, "value");
            if (row.GetAttribute("type") is { Length: > 0 } type && value != 0) {
                rows[type] = value;
            }
        }
        return rows;
    }

    private static XmlElement? Child(XmlElement parent, string name) {
        return parent.ChildNodes.OfType<XmlElement>().FirstOrDefault(child => child.Name == name);
    }

    private static float[] Numbers(string list) {
        return list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(text => float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0f).ToArray();
    }

    private static float[] Pad(float[] values, int length) {
        return values.Length >= length ? values[..length] : values.Concat(Enumerable.Repeat(0f, length - values.Length)).ToArray();
    }

    private static int Number(XmlElement? element, string attribute) {
        return element != null && int.TryParse(element.GetAttribute(attribute), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : 0;
    }
}
