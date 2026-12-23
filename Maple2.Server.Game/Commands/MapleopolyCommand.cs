using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Commands;

// Mapleopoly testing: "mapleopoly start [id]" runs an ended board row (BlueMarble) on this channel from now on, for
// its original length (MapleopolyStartRules), so the board dialog loads and rolls instead of answering the client's
// cannot-roll error (5). The channel's loaded players get the event's Add. Only this channel runs it; the World does
// not end it, it stops being active at its end like any event. The rows that gave the board's ticket while it ran
// (GameEventTable.BoardCompanions) run with it, but none whose ticket a row of its type gives already.
public class MapleopolyCommand : GameCommand {
    public MapleopolyCommand(GameSession session) : base(AdminPermissions.Debug, "mapleopoly", "Mapleopoly testing.") {
        AddCommand(new StartCommand(session));
    }

    private class StartCommand : Command {
        private readonly GameSession session;

        public StartCommand(GameSession session) : base("start", "Run an ended Mapleopoly board on this channel from now on.") {
            this.session = session;

            var id = new Argument<int>("id", () => 0, "The board's event id (0: the last one with rounds).");
            AddArgument(id);
            this.SetHandler<InvocationContext, int>(Handle, id);
        }

        private void Handle(InvocationContext ctx, int id) {
            if (Start(session, id, DateTime.Now, out string message)) {
                ctx.Console.Out.WriteLine(message);
                ctx.ExitCode = 0;
            } else {
                ctx.Console.Error.WriteLine(message);
                ctx.ExitCode = 1;
            }
        }
    }

    public static bool Start(GameSession session, int id, DateTime now, out string message) {
        GameEventTable table = session.ServerTableMetadata.GameEventTable;
        GameEventMetadata? board = MapleopolyStartRules.Pick(table.EndedBoards, id, out message);
        if (board == null) {
            return false;
        }
        if (session.FindEvent(GameEventType.BlueMarble).FirstOrDefault() is { } live) {
            // Without an id the start would pick the board the default already is (the last with rounds).
            if (live.Id != table.DefaultBoardId || id == 0) {
                message = $"Mapleopoly board {live.Id} is live until {live.Metadata.EndTime:yyyy-MM-dd HH:mm}.";
                return false;
            }
            // The ingest's default board gives way to the board a GM names, on this channel.
            session.RemoveEvent(live.Id);
        }

        GameEventMetadata moved = MapleopolyStartRules.Moved(board, now);
        // An earlier start of the same row that has ended is still held: it goes first, or the add is refused.
        session.RemoveEvent(moved.Id);
        var gameEvent = new GameEvent(moved);
        session.AddEvent(gameEvent);
        List<GameEventMetadata> companions = MapleopolyStartRules.CompanionsBeside(moved, table.BoardCompanions?.GetValueOrDefault(moved.Id) ?? [],
            session.Events.Select(running => running.Metadata).Concat(table.Entries.Values));
        foreach (GameEventMetadata companion in companions) {
            // As above: the row of an earlier start may still be held.
            session.RemoveEvent(companion.Id);
            session.AddEvent(new GameEvent(companion));
        }
        message = $"Mapleopoly board {moved.Id} runs {moved.StartTime:yyyy-MM-dd HH:mm} to {moved.EndTime:yyyy-MM-dd HH:mm}"
                  + (gameEvent.IsActive(now) ? "." : ", off now by its days or hours.")
                  + (companions.Count > 0 ? $" Tickets by event {string.Join(", ", companions.Select(companion => companion.Id))}." : string.Empty);
        return true;
    }
}
