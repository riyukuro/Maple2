using System.Xml;

namespace Maple2.File.Ingest.Mapper;

// Fixes for client trigger scripts that dead-end in a quest window a player can be in. Each fix finds its state by
// the state's name and the conditions it already has (names and parameters as NormalizeTriggerXmlNames writes them),
// so it applies to the data pack's copy and to the played client's alike, and does nothing to a script that differs.
public static class TriggerScriptFixes {
    // 02000026_in main: Anos (spawn point 102, npc 11003249) is spawned only by this
    // script, and only through the state the scripts call "condition check 02" while the 1568-1573 chain is under way.
    // That state leaves to "default state" (no Anos) when 50001573 is completed and to "Anos here 01" when a quest of
    // 50001568-50001573 can be completed; it has no other exit. 50001569 and 50001573 start at Anos, and their quest
    // scripts give the completions before them (50001568, 50001572, both at Anos) no redirect to the next quest's
    // talk, so a player who completes one of those and leaves the map before taking the next quest comes back to a
    // script stuck in that state and no Anos. The added last exit spawns Anos whenever 50001568 is completed and
    // 50001573 is not (the first exit still takes that case to the default state).
    private const string CheckCond02 = "\uC870\uAC74\uCCB4\uD06C02"; // "condition check 02"
    private const string AnosHere01 = "\uC544\uB178\uC2A4\uC788\uC74C01"; // "Anos here 01"
    private const string DefaultState = "\uAE30\uBCF8\uC0C1\uD0DC"; // "default state"

    // Applies the fixes whose state is found; returns how many were applied.
    public static int Apply(XmlDocument xml) {
        int applied = 0;
        if (AddQuestExit(xml, CheckCond02,
                required: [("9000", "50001573", "3", DefaultState), ("9000", "50001568-50001573", "2-2", AnosHere01)],
                added: ("9000", "50001568", "3", AnosHere01))) {
            applied++;
        }
        return applied;
    }

    // Appends a quest_user_detected exit to the state when the state holds the required exits, in that order, the
    // added exit's target state exists, and the state has no such exit yet.
    private static bool AddQuestExit(XmlDocument xml, string stateName,
            (string Box, string Quests, string States, string Target)[] required,
            (string Box, string Quests, string States, string Target) added) {
        XmlElement? state = xml.SelectNodes("//state")!.Cast<XmlElement>()
            .FirstOrDefault(node => node.GetAttribute("name") == stateName);
        if (state == null || !xml.SelectNodes("//state")!.Cast<XmlElement>().Any(node => node.GetAttribute("name") == added.Target)) {
            return false;
        }

        List<(string Box, string Quests, string States, string Target)> exits = state.ChildNodes.OfType<XmlElement>()
            .Where(node => node.Name == "condition" && node.GetAttribute("name") == "quest_user_detected" && !node.HasAttribute("negate"))
            .Select(node => (node.GetAttribute("box_ids"), node.GetAttribute("quest_ids"), node.GetAttribute("quest_states"),
                (node.SelectSingleNode("transition") as XmlElement)?.GetAttribute("state") ?? ""))
            .ToList();
        if (!exits.SequenceEqual(required) || exits.Contains(added)) {
            return false;
        }

        XmlElement condition = xml.CreateElement("condition");
        condition.SetAttribute("name", "quest_user_detected");
        condition.SetAttribute("box_ids", added.Box);
        condition.SetAttribute("quest_ids", added.Quests);
        condition.SetAttribute("quest_states", added.States);
        XmlElement transition = xml.CreateElement("transition");
        transition.SetAttribute("state", added.Target);
        condition.AppendChild(transition);

        XmlNode? last = state.ChildNodes.OfType<XmlElement>().LastOrDefault(node => node.Name == "condition");
        state.InsertAfter(condition, last);
        return true;
    }
}
