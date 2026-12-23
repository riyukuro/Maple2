using System.Xml;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// The additional effect levels whose <beginCondition><owner checkActivateBuff> is set, which the parser does not carry:
// a buff their hasBuffID names counts only while it is switched on (BeginConditionTarget.OnlyEnabledBuffs). Read from the
// same files as the parser, by effect id and level; a level row that is not available for the locale and features is
// skipped, and the first available row of a level counts, as in MotionHide. No <caster> or <target> test has the flag.
public sealed class EnabledBuffTests {
    private readonly HashSet<(int Id, short Level)> levels = [];
    private readonly HashSet<(int Id, short Level)> seen = [];

    public int Count => levels.Count;

    public EnabledBuffTests(M2dReader xmlReader) {
        foreach (PackFileEntry entry in xmlReader.Files.Where(file => file.Name.StartsWith("additionaleffect/") && file.Name.EndsWith(".xml"))) {
            if (int.TryParse(Path.GetFileNameWithoutExtension(entry.Name), out int id)) {
                AddFile(id, xmlReader.GetXmlDocument(entry));
            }
        }
    }

    public EnabledBuffTests() { }

    // The levels of one additionaleffect/<id>.xml.
    public void AddFile(int id, XmlDocument document) {
        XmlNodeList? rows = document.SelectNodes("//level");
        if (rows == null) {
            return;
        }
        foreach (XmlElement level in rows.OfType<XmlElement>()) {
            if (ClientListedRows.Available(level)) {
                Add(id, level);
            }
        }
    }

    private void Add(int id, XmlElement level) {
        if (!short.TryParse(level["BasicProperty"]?.GetAttribute("level"), out short value) || !seen.Add((id, value))) {
            return;
        }
        if (int.TryParse(level["beginCondition"]?["owner"]?.GetAttribute("checkActivateBuff"), out int flag) && flag != 0) {
            levels.Add((id, value));
        }
    }

    public bool Get(int id, short level) => levels.Contains((id, level));

    // The condition with the flag on its owner test, the only one that has it.
    public static BeginCondition With(BeginCondition condition, bool onlyEnabled) {
        return onlyEnabled && condition.Owner is { } owner ? condition with { Owner = owner with { OnlyEnabledBuffs = true } } : condition;
    }
}
