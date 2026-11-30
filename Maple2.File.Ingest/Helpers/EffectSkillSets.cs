using System.Xml;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;

namespace Maple2.File.Ingest.Helpers;

// The skill set each additional effect level gives its holder (<BasicProperty skillSetID>), read from the same files
// as the parser, by effect id and level, as MotionHide reads its flag: a level row that is not available for the
// locale and features is skipped, and the first available row of a level counts. The client adds the set when it gets
// the effect and takes it off at the removal (AdditionalCliList::Add and Remove, additionalcli_2.cpp:208-264).
public sealed class EffectSkillSets {
    private readonly Dictionary<(int Id, short Level), int> sets = new();
    private readonly HashSet<(int Id, short Level)> seen = [];

    public int Count => sets.Count;

    public EffectSkillSets(M2dReader xmlReader) {
        foreach (PackFileEntry entry in xmlReader.Files.Where(file => file.Name.StartsWith("additionaleffect/") && file.Name.EndsWith(".xml"))) {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(entry.Name), out int id)) {
                continue;
            }
            XmlNodeList? levels = xmlReader.GetXmlDocument(entry).SelectNodes("//level");
            if (levels == null) {
                continue;
            }
            foreach (XmlElement level in levels.OfType<XmlElement>()) {
                if (ClientListedRows.Available(level)) {
                    Add(id, level);
                }
            }
        }
    }

    private void Add(int id, XmlElement level) {
        XmlElement? basic = level.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == "BasicProperty");
        if (basic == null || !short.TryParse(basic.GetAttribute("level"), out short value) || !seen.Add((id, value))) {
            return;
        }
        if (int.TryParse(basic.GetAttribute("skillSetID"), out int set) && set != 0) {
            sets[(id, value)] = set;
        }
    }

    public int Get(int id, short level) => sets.GetValueOrDefault((id, level));
}
