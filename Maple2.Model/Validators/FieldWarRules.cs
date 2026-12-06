using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// The field war (KR features Fieldwar01/02): a time event of type 7 opens one war of its group for LifeTime. The
// client shows the announce (FieldWar mode 0: the war id and its close time, AnnounceId) as a side popup by Neirin, and its button sends
// SidePopup 1 with no id. The war's map (02020061-02020065, instancefield type FieldWar, at most 10 players) runs
// its trigger: main waits at its user count state for the user value FieldGameStart, 1 starts the war, 2 sends the
// players out ("room closed") and ends it.
//
// Chosen here (the server's side is not in the client): the announce goes to the players that meet the constants
// FieldWarRequireLevel and FieldWarRequireAchieveID, in the fields the global portal announce goes to; a room takes
// players for FieldWarInstanceEnterableDurationSeconds from its first one, then FieldGameStart is 1 when it holds
// FieldWarRequirePlayerCount players, else 2. A join after that window, or into a full room, opens a new room.
public static class FieldWarRules {
    public const int TimeEventType = 7;
    public const string StartKey = "FieldGameStart";
    public const int Start = 1;
    public const int Close = 2;

    // The long of the announce: the client puts it in the side popup's "expire" member (scenestategame.cpp:9120,
    // uisidepopuptalk_1.cpp:327), as the wedding popup puts its end time there in unix seconds (weddingmanager.cpp:950).
    // KMS2 sends the war's close time: its run's start plus the event's lifeTime, in unix seconds. The server also
    // names the open war by it (the SidePopup enter has no id), so a run closing no later than the last one gets
    // the last one's plus 1 (no KR run does: the two events are an hour apart).
    public static long AnnounceId(DateTimeOffset closeTime, long lastId) => Math.Max(closeTime.ToUnixTimeSeconds(), lastId + 1);

    // The war of the group a run opens: each row by its pickWeight. The roll is in [0, TotalWeight).
    public static FieldWarMetadata? Pick(IEnumerable<FieldWarMetadata> wars, int groupId, int roll) {
        foreach (FieldWarMetadata war in Group(wars, groupId)) {
            if (roll < war.PickWeight) {
                return war;
            }
            roll -= war.PickWeight;
        }
        return null;
    }

    // The lifetime of a war opened out of its schedule: the lifeTime of the lowest time event row of its group, null
    // when no row runs the group (or gives it no lifetime).
    public static TimeSpan? LifeTime(FieldWarMetadata war, IEnumerable<FieldWarEventMetadata> events) {
        FieldWarEventMetadata? row = events.Where(e => e.GroupId == war.GroupId && e.LifeTime > TimeSpan.Zero).MinBy(e => e.Id);
        return row?.LifeTime;
    }

    public static int TotalWeight(IEnumerable<FieldWarMetadata> wars, int groupId) {
        return Group(wars, groupId).Sum(war => war.PickWeight);
    }

    private static IEnumerable<FieldWarMetadata> Group(IEnumerable<FieldWarMetadata> wars, int groupId) {
        return wars.Where(war => war.GroupId == groupId && war.PickWeight > 0).OrderBy(war => war.Id);
    }

    // FieldWarEnd isClear 1 (the war maps' triggers, after their own GiveRewardContent per phase): the reward
    // content (fieldwardata rewardID) of the war of the map, 0 for none. Chosen here: the war is found by its map (each
    // KR war has its own), the lowest id if several share one; a failed war (isClear 0) gives nothing.
    public static int ClearReward(IEnumerable<FieldWarMetadata> wars, int mapId, bool isClear) {
        if (!isClear) {
            return 0;
        }
        return wars.Where(war => war.MapId == mapId).OrderBy(war => war.Id).FirstOrDefault()?.RewardId ?? 0;
    }

    // A constant of 0 asks for nothing.
    public static bool Eligible(int level, int requireLevel, int requireAchievementId, Func<int, bool> hasAchievement) {
        return level >= requireLevel && (requireAchievementId <= 0 || hasAchievement(requireAchievementId));
    }

    public static int StartValue(int players, int requirePlayers) {
        return players >= requirePlayers ? Start : Close;
    }

    // Whether a join opens a new room: none yet, the room's enter window is over, or it is full.
    public static bool NeedsNewRoom(int roomId, long openedTick, long nowTick, int enterSeconds, int joined, int maxCount) {
        return roomId == 0 || nowTick - openedTick >= enterSeconds * 1000L || (maxCount > 0 && joined >= maxCount);
    }
}
