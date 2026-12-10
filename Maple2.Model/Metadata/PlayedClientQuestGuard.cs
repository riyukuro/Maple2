namespace Maple2.Model.Metadata;

// The quests the played client cannot finish (MS2_PLAYED_CLIENT_XML). The server refuses entry to a map the played
// client lacks (PlayedClientMaps) and has no map at all for an id the ingest built none of, so a quest whose start or
// complete npc stands only on such maps, or whose script moves the player to such a map, can be accepted but never
// finished. The ingest leaves those quests out, and every quest that needs one of them before it, so the chain stops at
// the last quest the client can play instead of offering a dead end.
public static class PlayedClientQuestGuard {
    public record Quest(
        int Id,
        int StartNpc,
        int CompleteNpc,
        IReadOnlyCollection<int> RequireQuests,
        IReadOnlyCollection<int> SelectableQuests,
        IReadOnlyCollection<int> MoveMapIds);

    // The quests to leave out, each with the reason. npcMaps holds the maps an npc is placed on. An npc with no known
    // placement does not count against a quest: some quest npcs stand on no map at all and are reached otherwise.
    // A quest is left out when its start or complete npc is placed only on lacking maps, when a script move goes to a
    // lacking map, when a quest it requires is left out, or when every quest of its selectable list is left out.
    public static Dictionary<int, string> LeftOut(IEnumerable<Quest> quests, IReadOnlyDictionary<int, HashSet<int>> npcMaps, Func<int, bool> lacks) {
        List<Quest> all = quests.ToList();
        var dropped = new Dictionary<int, string>();
        foreach (Quest quest in all) {
            string? reason = NpcReason("start", quest.StartNpc, npcMaps, lacks)
                             ?? NpcReason("complete", quest.CompleteNpc, npcMaps, lacks)
                             ?? MoveReason(quest.MoveMapIds, lacks);
            if (reason != null) {
                dropped[quest.Id] = reason;
            }
        }

        bool changed = true;
        while (changed) {
            changed = false;
            foreach (Quest quest in all) {
                if (dropped.ContainsKey(quest.Id)) {
                    continue;
                }
                string? reason = null;
                foreach (int required in quest.RequireQuests) {
                    if (dropped.ContainsKey(required)) {
                        reason = $"requires quest {required}, which is left out";
                        break;
                    }
                }
                if (reason == null && quest.SelectableQuests.Count > 0 && quest.SelectableQuests.All(dropped.ContainsKey)) {
                    reason = $"every selectable quest it requires is left out ({string.Join(", ", quest.SelectableQuests)})";
                }
                if (reason != null) {
                    dropped[quest.Id] = reason;
                    changed = true;
                }
            }
        }
        return dropped;
    }

    private static string? NpcReason(string role, int npcId, IReadOnlyDictionary<int, HashSet<int>> npcMaps, Func<int, bool> lacks) {
        if (npcId == 0 || !npcMaps.TryGetValue(npcId, out HashSet<int>? maps) || maps.Count == 0 || !maps.All(lacks)) {
            return null;
        }
        return $"{role} npc {npcId} is only on maps the played client lacks ({string.Join(", ", maps.Order())})";
    }

    private static string? MoveReason(IReadOnlyCollection<int> moveMapIds, Func<int, bool> lacks) {
        foreach (int mapId in moveMapIds) {
            if (mapId != 0 && lacks(mapId)) {
                return $"a script moves the player to map {mapId}, which the played client lacks";
            }
        }
        return null;
    }
}
