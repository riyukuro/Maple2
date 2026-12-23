using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Model.Validators;

// The GM start of a Mapleopoly board (the "mapleopoly start" debug command). Every KR board row (BlueMarble) has
// ended, and with no live board the client's dialog only gets its cannot-roll error (5). The ingest keeps the ended
// board rows apart from the running events (GameEventTable.EndedBoards: never active, nothing else reads them), and
// the command runs one of them on the GM's channel from now on, for its original length and with its own days and
// hours.
public static class MapleopolyStartRules {
    // The ended rows kept for the start: the boards whose data was read, less those the ingest put back into the
    // events under the same id (a replay): the start's RemoveEvent of that id would end the running one.
    public static Dictionary<int, GameEventMetadata> Kept(IEnumerable<GameEventMetadata> ended, Func<int, bool>? running = null) =>
        ended.Where(gameEvent => gameEvent.Type == GameEventType.BlueMarble && gameEvent.Data is BlueMarble
                                 && running?.Invoke(gameEvent.Id) != true)
            .ToDictionary(gameEvent => gameEvent.Id);

    // The board to start: the given id (0: the one that ended last among those with rounds, the only ones with lap
    // rewards; else the one that ended last). Null with a reason when there is none.
    public static GameEventMetadata? Pick(IReadOnlyDictionary<int, GameEventMetadata>? boards, int id, out string message) {
        message = string.Empty;
        if (boards == null || boards.Count == 0) {
            message = "No ended Mapleopoly board in the data.";
            return null;
        }
        if (id != 0) {
            if (boards.TryGetValue(id, out GameEventMetadata? named)) {
                return named;
            }
            message = $"No ended Mapleopoly board {id}; boards: {string.Join(", ", boards.Keys.Order())}.";
            return null;
        }
        return boards.Values
            .OrderByDescending(board => board.Data is BlueMarble { Rounds.Length: > 0 })
            .ThenByDescending(board => board.EndTime)
            .ThenByDescending(board => board.Id)
            .First();
    }

    // The board moved to start now, with its original length.
    public static GameEventMetadata Moved(GameEventMetadata board, DateTime now) =>
        board with { StartTime = now, EndTime = now + (board.EndTime - board.StartTime) };

    // The items a play-time or daily login row gives.
    public static IEnumerable<int> GivenItems(GameEventData? data) {
        return data switch {
            DTReward dtReward => dtReward.Entries.Select(entry => entry.Item.ItemId),
            DailyLoginReward daily => daily.Items.Select(item => item.ItemId),
            _ => [],
        };
    }

    // The board's companions (the play-time and daily login rows that give its ticket) for the time the moved board
    // runs. A row of the same type among `others` that gives the ticket too is not doubled: a companion ends where
    // the first such row starts, and one that would have no time left is left out.
    public static List<GameEventMetadata> CompanionsBeside(GameEventMetadata moved, IEnumerable<GameEventMetadata> companions,
                                                           IEnumerable<GameEventMetadata> others) {
        var rows = new List<GameEventMetadata>();
        if (moved.Data is not BlueMarble board) {
            return rows;
        }
        int ticket = board.RequiredItem.ItemId;
        List<GameEventMetadata> givers = others.Where(other => GivenItems(other.Data).Contains(ticket)).ToList();
        foreach (GameEventMetadata companion in companions) {
            DateTime end = givers
                .Where(other => other.Type == companion.Type && other.EndTime > moved.StartTime)
                .Select(other => other.StartTime)
                .Append(moved.EndTime)
                .Min();
            if (end > moved.StartTime) {
                rows.Add(companion with { StartTime = moved.StartTime, EndTime = end });
            }
        }
        return rows;
    }
}
