using Maple2.Model.Metadata;

namespace Maple2.Model.Game.Dungeon;

// A character's best score of an arcade game in an arcade season and the time it was set (epoch seconds). A game
// replaces it only with a higher score: the first game sets it, an equal score keeps the older record.
public record ArcadeBest(int ArcadeId, int Score, long SetTime) {
    public static bool Replaces(ArcadeBest? best, int score) => best == null || score > best.Score;

    // The arcade season (seasondata, type 4, weekly) that holds the time: start <= time < end. Once the table's last
    // season is over the seasons roll on: each one lasts as long as the last row did and takes the next id, so the
    // boards keep working when the data's rows end (the client's CSeasonDataTable::GetCurrentID has no season there
    // and gives 0, which the ranking requests map to this season, see CurrentSeason). 0 before the first season, in a
    // gap between two rows and for an empty table.
    public static int SeasonAt(IReadOnlyDictionary<int, SeasonDataTable.Entry> seasons, DateTime time) {
        int season = ColosseumBest.SeasonAt(seasons, time);
        if (season != 0 || seasons.Count == 0) {
            return season;
        }

        SeasonDataTable.Entry last = seasons.Values.MaxBy(entry => entry.EndTime)!;
        TimeSpan length = last.EndTime - last.StartTime;
        if (time < last.EndTime || length <= TimeSpan.Zero) {
            return 0;
        }
        return last.Id + 1 + (int) ((time - last.EndTime).Ticks / length.Ticks);
    }

    // The season a ranking request names: the id the client sent, or the season now for 0 (a client whose own season
    // table has no current arcade season sends 0).
    public static int CurrentSeason(IReadOnlyDictionary<int, SeasonDataTable.Entry> seasons, int requested, DateTime now) =>
        requested != 0 ? requested : SeasonAt(seasons, now);
}
