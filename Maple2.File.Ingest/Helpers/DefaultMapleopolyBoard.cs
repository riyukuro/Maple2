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
// (KR 270005: 30001179); a client whose item data lacks it cannot hold the dice.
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
}
