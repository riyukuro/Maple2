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

    // Quest chains whose next quest starts at an npc only this script spawns. The script's own exits show the npc while a
    // quest of the chain can be completed, so a player who completed one and left before taking the next came back to
    // no npc, and the chain could not go on: no completion talk of these quests goes on to the next quest's
    // (questscript_epic.xml: no redirect). Each window's added exit goes where the script's own completable exit goes
    // (a scene before the npc plays again, as it does with the quest completable), for a player who completed the one
    // quest and does not hold the next, so it closes when the next quest is taken. These are all such quests of the KR
    // data that do not start by themselves or by mail (NA has the same scripts), but for the chain above.
    private static readonly (Exit[] Required, int TargetOf, string Spawn, (string Completed, string Next)[] Windows)[] ChainWindows = [
        // 63000042_cs wakeup02
        ([new("9900", "60100005-60100010", "2-2")], 0, "103", [("60100005", "60100010")]),
        // 52000124_qd main
        ([new("2001", "60100105-60100110", "2-2"), new("2001", "60100110", "3")], 0, "201", [("60100105", "60100110")]),
        // 52000037_qd main
        ([new("9000", "60100125", "1"), new("9000", "60100125-60100135", "2-2"), new("9000", "60100135", "3")], 1, "603",
            [("60100125", "60100130"), ("60100130", "60100135")]),
        // 52000124_qd main_01
        ([new("2001", "60100145", "1"), new("2001", "60100145-60100150", "2-2")], 1, "301", [("60100145", "60100150")]),
        // 52000125_qd main and main_01
        ([new("2001", "60100185", "1"), new("2001", "60100185-60100195", "2-2")], 1, "102",
            [("60100185", "60100190"), ("60100190", "60100195")]),
        ([new("2001", "60100190-60100195", "2-2")], 0, "202", [("60100190", "60100195")]),
        // 52000127_qd main
        ([new("2001", "60100215-60100220", "2-2"), new("2001", "60100220-60100230", "2-2")], 1, "101", [("60100220", "60100225")]),
        // 52000055_qd jordy
        ([new("9000", "60100120-60100130", "1-1"), new("9000", "60100235-60100240", "2-2")], 1, "103", [("60100235", "60100240")]),
    ];

    private readonly record struct Exit(string Box, string Quests, string States);

    // Applies the fixes whose state is found; returns how many were applied.
    public static int Apply(XmlDocument xml) {
        int applied = 0;
        foreach ((Exit[] required, int targetOf, string spawn, (string Completed, string Next)[] windows) in ChainWindows) {
            if (AddWindowExits(xml, required, targetOf, spawn, windows)) {
                applied++;
            }
        }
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
        if (FindState(states, required.Select(exit => new Exit(exit.Box, exit.Quests, exit.States))) is not { } match) {
            return false;
        }
        string target = Exits(match)[targetOf].Target;
        if (!Spawns(states.FirstOrDefault(state => state.GetAttribute("name") == target), targetSpawns)) {
            return false;
        }

        AppendExit(match, new Exit(added.Box, added.Quests, added.States), target);
        return true;
    }

    // The same for the windows of a chain; the spawn may stand in any state the target leads to (a scene comes first).
    private static bool AddWindowExits(XmlDocument xml, Exit[] required, int targetOf, string spawn, (string Completed, string Next)[] windows) {
        List<XmlElement> states = xml.SelectNodes("//state")!.Cast<XmlElement>().ToList();
        if (FindState(states, required) is not { } match) {
            return false;
        }
        string target = Exits(match)[targetOf].Target;
        if (!LeadsTo(states, target).Any(state => Spawns(state, spawn))) {
            return false;
        }

        foreach ((string completed, string next) in windows) {
            AppendExit(match, new Exit(required[targetOf].Box, completed, "3"), target).SetAttribute("without_quest_ids", next);
        }
        return true;
    }

    private static XmlElement? FindState(List<XmlElement> states, IEnumerable<Exit> required) {
        List<XmlElement> found = states.Where(state => Exits(state).Select(exit => new Exit(exit.Box, exit.Quests, exit.States))
            .SequenceEqual(required)).ToList();
        return found.Count == 1 ? found[0] : null;
    }

    private static bool Spawns(XmlElement? state, string spawnId) => state?.SelectNodes("onEnter/action[@name='spawn_monster']")!
        .Cast<XmlElement>().Any(action => action.GetAttribute("spawn_ids").Split(',').Contains(spawnId)) ?? false;

    // The named state and every state its transitions lead to.
    private static List<XmlElement> LeadsTo(List<XmlElement> states, string name) {
        List<XmlElement> reached = [];
        Queue<string> names = new([name]);
        while (names.TryDequeue(out string? next)) {
            if (states.FirstOrDefault(state => state.GetAttribute("name") == next) is not { } state || reached.Contains(state)) {
                continue;
            }
            reached.Add(state);
            foreach (XmlElement transition in state.SelectNodes("condition/transition")!) {
                names.Enqueue(transition.GetAttribute("state"));
            }
        }
        return reached;
    }

    private static XmlElement AppendExit(XmlElement state, Exit exit, string target) {
        XmlDocument xml = state.OwnerDocument;
        XmlElement condition = xml.CreateElement("condition");
        condition.SetAttribute("name", "quest_user_detected");
        condition.SetAttribute("box_ids", exit.Box);
        condition.SetAttribute("quest_ids", exit.Quests);
        condition.SetAttribute("quest_states", exit.States);
        XmlElement transition = xml.CreateElement("transition");
        transition.SetAttribute("state", target);
        condition.AppendChild(transition);
        state.InsertAfter(condition, state.ChildNodes.OfType<XmlElement>().Last(node => node.Name == "condition"));
        return condition;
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
