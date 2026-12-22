using System.Globalization;
using System.Xml;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.Model.Metadata;

namespace Maple2.File.Ingest.Helpers;

// What the rebuilt npc AI needs to know of a skill level: the sequence of its first motion, and whether it has a reach.
// A skill with none (a buff on the caster, a summon) is cast where the npc stands; for the others the Game server reads
// the reach itself (AiSkillReach: the auto targeting distance, else the first attack's range).
public record NpcSkillShape(string Sequence, bool HasReach) {
    public static Dictionary<(int Id, short Level), NpcSkillShape> Read(M2dReader xmlReader, string language, M2dReader? playedReader) {
        var autoTargeting = new HashSet<(int, short)>();
        var shapes = new Dictionary<(int, short), NpcSkillShape>();
        foreach (var entry in new SkillParser(xmlReader, language).Parse()) {
            foreach (var level in entry.Item3.level) {
                (int, short) key = (entry.Item1, level.value);
                var motion = level.motion.FirstOrDefault();
                var range = motion?.attack.FirstOrDefault()?.rangeProperty;
                if (level.autoTargeting?.autoTargetingMaxDistance > 0) {
                    autoTargeting.Add(key);
                }
                shapes[key] = new NpcSkillShape(motion?.motionProperty.sequenceName ?? "",
                    autoTargeting.Contains(key) || range?.distance > 0 || range?.endWidth > 0);
            }
        }
        if (playedReader == null) {
            return shapes;
        }
        // The played client's motions and ranges replace the pack's, as in the skill ingest; the auto targeting stays the pack's.
        foreach ((int id, (_, List<(short, XmlElement)> levels)) in PlayedClientSkills.SelectSkills(
                     playedReader.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name)).Select(file => playedReader.GetXmlDocument(file)),
                     ClientListedRows.Available)) {
            foreach ((short value, XmlElement level) in levels) {
                XmlElement? motion = level["motion"];
                XmlElement? range = motion?["attack"]?["range"];
                shapes[(id, value)] = new NpcSkillShape(motion?.GetAttribute("sequenceName") ?? "",
                    autoTargeting.Contains((id, value)) || Real(range, "distance") > 0 || Real(range, "endWidth") > 0);
            }
        }
        return shapes;
    }

    private static float Real(XmlElement? element, string name) =>
        float.TryParse(element?.GetAttribute(name), NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : 0;
}
