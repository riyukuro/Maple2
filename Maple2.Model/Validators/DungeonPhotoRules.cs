using Maple2.Model.Enum;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// The closing photo's entries (RoomDungeon 10, UIDungeonClosingPhotoDialog::OnClosingPhotoPacket,
// uidungeonclosingphotodialog.cpp:377-421): per player one record type with its value, and the run's rank, which the
// photo shows as the rank{n} clip when it is 0 or more (FUN_140e0f790, :463-496; GetRankName, dungeonroom.cpp:272).
//
// From the GMS2 retail evidence (35 photos, 36 entries; GMS2 sends the photo as its RoomDungeon 11 with the same body):
// - the record type is one of 0, 1, 2, 3, 5, 6 and 8, each 4 to 7 times, in no order a player's values explain
//   (a 2,077,665 damage run shows its damage, a 944-hit run its hit count, a run with one boss shows 1 boss final
//   blow), so it is picked at random; types 4 (move distance), 7 (monster kills) and 9 (basic attack damage) never
//   come, so they are not picked;
// - the value is the run's own value, not one more (a boss room shows 1 boss final blow), and may be 0 (the client
//   then shows no text);
// - the rank goes with the run's score the result packet (DungeonReward 0) sends: -1 in the 23 results with no
//   score (-1), 0 to 5 in the 12 with one, rising with the score in each room (0, 1, 2 and 5 at 0, 500, 1000 and
//   2500 in one room), on a fail too.
// Chosen here: the players of one photo get different types while types are left, as before.
public static class DungeonPhotoRules {
    public static readonly DungeonAccumulationRecordType[] PhotoTypes = [
        DungeonAccumulationRecordType.TotalDamage,
        DungeonAccumulationRecordType.TotalHealing,
        DungeonAccumulationRecordType.TotalHitCount,
        DungeonAccumulationRecordType.BossFinalBlows,
        DungeonAccumulationRecordType.TotalCriticalDamage,
        DungeonAccumulationRecordType.MaximumCriticalDamage,
        DungeonAccumulationRecordType.HitsTaken,
    ];

    /// <summary>
    /// The rank of the player's run as the result sends it (DungeonManager.UpdateRankScore): the rank of the run's
    /// score in the room's rank table, None (-1) for a room without one and for a run without missions: it has no
    /// score (the GMS2 retail evidence sends -1 with no score), and a group type's default table (every KR normal
    /// room, none of which has missions) would otherwise rank its 0 as a rank clip.
    /// </summary>
    public static DungeonMissionRank Rank(DungeonUserRecord record, DungeonMissionRankMetadata? rankTable) {
        if (rankTable == null || record.Missions.Count == 0) {
            return DungeonMissionRank.None;
        }
        short score = DungeonScoreRules.RunScore(record.Missions.Values.Select(mission => mission.Score), rankTable.MaxScore);
        return DungeonScoreRules.Rank(rankTable.Scores, score);
    }

    /// <summary>
    /// One entry per player, in the order given. pick(n) returns an index below n (Random.Next).
    /// </summary>
    public static List<DungeonUserResult> Entries(IEnumerable<DungeonUserRecord> players, DungeonMissionRankMetadata? rankTable, Func<int, int> pick) {
        var entries = new List<DungeonUserResult>();
        var left = new List<DungeonAccumulationRecordType>(PhotoTypes);
        foreach (DungeonUserRecord record in players) {
            if (left.Count == 0) {
                left.AddRange(PhotoTypes);
            }
            int index = pick(left.Count);
            DungeonAccumulationRecordType type = left[index];
            left.RemoveAt(index);
            int value = (int) Math.Clamp(record.Accumulation(type), 0, int.MaxValue);
            entries.Add(new DungeonUserResult(record.CharacterId, type, value) {
                MissionRank = Rank(record, rankTable),
            });
        }
        return entries;
    }
}
