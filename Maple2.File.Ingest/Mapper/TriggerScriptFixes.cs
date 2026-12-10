using System.Xml;

namespace Maple2.File.Ingest.Mapper;

// Fixes for client trigger scripts that dead-end in a quest window a player can be in. Each fix finds its state by
// the conditions it already has (names and parameters as NormalizeTriggerXmlNames writes them) and by what their
// target state does, never by the state's name, so it applies to the data pack's copy and to the played client's
// alike, and does nothing to a script that differs.
public static class TriggerScriptFixes {
    // 02000026_in main: Anos (spawn point 102, npc 11003249) is spawned only by this
    // script, and only through the state the scripts call "condition check 02" while the 1568-1573 chain is under way.
    // That state leaves to "default state" (no Anos) when 50001573 is completed and to "Anos here 01" when a quest of
    // 50001568-50001573 can be completed; it has no other exit. 50001569 and 50001573 start at Anos, and their quest
    // scripts give the completions before them (50001568, 50001572, both at Anos) no redirect to the next quest's
    // talk, so a player who completes one of those and leaves the map before taking the next quest comes back to a
    // script stuck in that state and no Anos. The state is found by its two exits and the Anos spawn of their target.
    // The added last exit goes to Anos whenever 50001568 is completed (the first exit still takes the 50001573-completed
    // case to the default state), so Anos stands there from 50001568 completed until 50001573 completed, also while
    // 50001569-50001573 run (the client script already showed him whenever one of them could be completed).

    // Applies the fixes whose state is found; returns how many were applied.
    public static int Apply(XmlDocument xml) {
        int applied = 0;
        if (AddQuestExit(xml,
                required: [("9000", "50001573", "3"), ("9000", "50001568-50001573", "2-2")],
                added: ("9000", "50001568", "3"), targetOf: 1, targetSpawns: "102")) {
            applied++;
        }
        return applied;
    }

    // Appends a quest_user_detected exit to the one state whose conditions are exactly the required exits, in that
    // order, when the target (the transition of required exit targetOf) spawns targetSpawns. States are matched by
    // their conditions only, so the client's state names do not appear here.
    private static bool AddQuestExit(XmlDocument xml, (string Box, string Quests, string States)[] required,
            (string Box, string Quests, string States) added, int targetOf, string targetSpawns) {
        List<XmlElement> states = xml.SelectNodes("//state")!.Cast<XmlElement>().ToList();
        List<XmlElement> found = states.Where(state => Exits(state).Select(exit => (exit.Box, exit.Quests, exit.States))
            .SequenceEqual(required)).ToList();
        if (found.Count != 1) {
            return false;
        }
        XmlElement match = found[0];
        string target = Exits(match)[targetOf].Target;
        XmlElement? targetState = states.FirstOrDefault(state => state.GetAttribute("name") == target);
        bool spawns = targetState?.SelectNodes("onEnter/action[@name='spawn_monster']")!.Cast<XmlElement>()
            .Any(action => action.GetAttribute("spawn_ids") == targetSpawns) ?? false;
        if (!spawns) {
            return false;
        }

        XmlElement condition = xml.CreateElement("condition");
        condition.SetAttribute("name", "quest_user_detected");
        condition.SetAttribute("box_ids", added.Box);
        condition.SetAttribute("quest_ids", added.Quests);
        condition.SetAttribute("quest_states", added.States);
        XmlElement transition = xml.CreateElement("transition");
        transition.SetAttribute("state", target);
        condition.AppendChild(transition);
        match.InsertAfter(condition, match.ChildNodes.OfType<XmlElement>().Last(node => node.Name == "condition"));
        return true;
    }

    // The state's conditions when every one is a quest_user_detected exit without negate, else none.
    private static List<(string Box, string Quests, string States, string Target)> Exits(XmlElement state) {
        List<XmlElement> conditions = state.ChildNodes.OfType<XmlElement>().Where(node => node.Name == "condition").ToList();
        if (conditions.Any(node => node.GetAttribute("name") != "quest_user_detected" || node.HasAttribute("negate"))) {
            return [];
        }
        return conditions.Select(node => (node.GetAttribute("box_ids"), node.GetAttribute("quest_ids"), node.GetAttribute("quest_states"),
            (node.SelectSingleNode("transition") as XmlElement)?.GetAttribute("state") ?? "")).ToList();
    }
}
