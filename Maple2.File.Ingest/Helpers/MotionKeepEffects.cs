using System.Xml;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;

namespace Maple2.File.Ingest.Helpers;

// The keep effect of each additional effect level (<MotionProperty keepEffect>, which the parser does not carry): the
// effect the client plays on the holder for as long as the effect is on. The client starts it when the effect is added
// (AdditionalCli::Update plays it while m_nKeepEffect is 0, additionalcli_1.cpp:269-296) and ends it when the effect is
// removed (RemoveKeepEffect, :299-310); a level change by an update does not restart it (DecodeModifyPacket,
// :184-193), so a level whose keep effect differs from the held level's has to be an add after a remove.
// Read from the same files as the parser, by effect id and level; a level row that is not available for the locale
// and features is skipped, and the first available row of a level counts, as in MotionHide.
public sealed class MotionKeepEffects {
    private readonly Dictionary<(int Id, short Level), string> effects = [];
    private readonly HashSet<(int Id, short Level)> seen = [];

    public int Count => effects.Count;

    public MotionKeepEffects(M2dReader xmlReader) {
        foreach (PackFileEntry entry in xmlReader.Files.Where(file => file.Name.StartsWith("additionaleffect/") && file.Name.EndsWith(".xml"))) {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(entry.Name), out int id)) {
                continue;
            }
            AddFile(id, xmlReader.GetXmlDocument(entry));
        }
    }

    public MotionKeepEffects() { }

    // The levels of one additionaleffect/<id>.xml.
    public void AddFile(int id, XmlDocument document) {
        XmlNodeList? levels = document.SelectNodes("//level");
        if (levels == null) {
            return;
        }
        foreach (XmlElement level in levels.OfType<XmlElement>()) {
            if (ClientListedRows.Available(level)) {
                Add(id, level);
            }
        }
    }

    private void Add(int id, XmlElement level) {
        XmlElement? basic = level.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == "BasicProperty");
        if (basic == null || !short.TryParse(basic.GetAttribute("level"), out short value) || !seen.Add((id, value))) {
            return;
        }
        XmlElement? motion = level.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == "MotionProperty");
        string name = motion?.GetAttribute("keepEffect").Trim() ?? "";
        if (name.Length > 0) {
            effects[(id, value)] = name;
        }
    }

    // The level's keep effect name; null when it has none.
    public string? Get(int id, short level) => effects.TryGetValue((id, level), out string? name) ? name : null;
}
