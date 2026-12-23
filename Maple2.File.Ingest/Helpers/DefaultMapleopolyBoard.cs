using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.File.Ingest.Helpers;

// The Mapleopoly board out of the box. The client's board dialog (UIBlueMarbleGameDialog) answers only while a
// BlueMarble game event runs, and every board row of the server pack has ended (KR 270001..270005, the last, 270005,
// the only one with lap rewards: the retail GameEvent packet of build 2500 names that row with its 14 rewards,
// rounds 0 to 50). When the data has no board row that runs or is still to come, the ingest runs the board the GM
// start would pick (MapleopolyStartRules.Pick: the one with rounds that ended last) from the ingest day on, with its
// own id, tiles, rewards, days and hours; chosen here: the end is Horizon ahead, as the board has no season to roll
// on to, and a later ingest makes the same row for the same data. The row's dice item is the board's own
// (KR 270005: 30001179); a client whose item data lacks it cannot hold the dice. The board's companions
// (AttendGiftReplay.Companions), the ended rows that gave its ticket while it ran, run with it, with their own
// amounts and mails (KR and NA 270005: 120153, 2 tickets by mail once a day, and 160101, 1, 1 and 2 tickets after 20,
// 40 and 60 minutes of play in a day).
public static class DefaultMapleopolyBoard {
    public static readonly TimeSpan Horizon = TimeSpan.FromDays(20 * 365);

    public static List<GameEventMetadata> Rows(IEnumerable<GameEventMetadata> events, DateTime now, ICollection<int> takenIds) {
        var rows = new List<GameEventMetadata>();
        List<GameEventMetadata> all = events.ToList();
        if (all.Any(gameEvent => gameEvent is { Type: GameEventType.BlueMarble, Data: BlueMarble } && gameEvent.EndTime >= now)) {
            return rows;
        }
        // The ended boards, less the ones the data holds as running rows (none by the test above).
        Dictionary<int, GameEventMetadata> boards = MapleopolyStartRules.Kept(all);
        GameEventMetadata? board = MapleopolyStartRules.Pick(boards, 0, out _);
        if (board == null || takenIds.Contains(board.Id)) {
            return rows;
        }
        DateTime start = DateTime.SpecifyKind(now.Date, DateTimeKind.Unspecified);
        rows.Add(board with { StartTime = start, EndTime = start + Horizon });
        return rows;
    }

    // The companion rows to run beside the added board, for as long as it runs. They are found by the board's own ended
    // row, whose dates they share. Left out: a row that is running already, one with an item the client does not have,
    // and one whose ticket another row of its type gives now; a row that is still to come ends it at its start.
    public static List<GameEventMetadata> Companions(GameEventMetadata added, IReadOnlyCollection<GameEventMetadata> ended,
                                                     IReadOnlyDictionary<int, GameEventMetadata> running, Func<int, int> clientRank) {
        GameEventMetadata? board = ended.FirstOrDefault(gameEvent => gameEvent.Id == added.Id);
        return board == null ? [] : MapleopolyStartRules.CompanionsBeside(added, Playable(board, ended, running, clientRank), running.Values);
    }

    // The companions of each ended board, at their own dates, for the GM start (GameEventTable.BoardCompanions).
    public static Dictionary<int, GameEventMetadata[]> ByBoard(IEnumerable<GameEventMetadata> boards, IReadOnlyCollection<GameEventMetadata> ended,
                                                               IReadOnlyDictionary<int, GameEventMetadata> running, Func<int, int> clientRank) =>
        boards.Select(board => (board.Id, Rows: Playable(board, ended, running, clientRank)))
            .Where(entry => entry.Rows.Length > 0)
            .ToDictionary(entry => entry.Id, entry => entry.Rows);

    private static GameEventMetadata[] Playable(GameEventMetadata board, IEnumerable<GameEventMetadata> ended,
                                                IReadOnlyDictionary<int, GameEventMetadata> running, Func<int, int> clientRank) =>
        AttendGiftReplay.Companions(board, ended)
            .Where(row => !running.ContainsKey(row.Id) && AttendGiftReplay.ClientHasRewards(row, clientRank))
            .ToArray();
}
