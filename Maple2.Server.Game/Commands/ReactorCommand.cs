using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Commands;

// Reactor event testing: "reactor start <eventId> [fields...] [--daily N] [--minutes M]" starts a channel-local
// Reactor game event (GameEventType.reactor, wire name "Reactor") for M minutes without a re-ingest. Loaded
// sessions receive GameEventPacket.Add so clients register ReactorContext (CGameRule::SetReactor) for
// CanCreateReactor / CheckReactorGameEvent, and ItemUseHandler.HandleCreateReactor -> ReactorEvent.Check allows
// placing reactors until the window expires (GameServer.SendEventEdges sends GameEventPacket.Remove) or
// "reactor stop" (alias "end") stops it early. Gated by AdminPermissions.Debug like itembox and mapleopoly.
public class ReactorCommand : GameCommand {
    public ReactorCommand(GameSession session) : base(AdminPermissions.Debug, "reactor", "Start or stop a Reactor game event on this channel.") {
        AddCommand(new StartCommand(session));
        AddCommand(new StopCommand(session));
    }

    private class StartCommand : Command {
        private readonly GameSession session;

        public StartCommand(GameSession session) : base("start", "Start a Reactor game event on this channel.") {
            this.session = session;

            var eventId = new Argument<int>("eventId", "Reactor game event id from reactor.xml (e.g. 900051 or 900080).");
            var fields = new Argument<string[]>("fields", () => [], "Field ids (comma or space separated; omit for current field).") {
                Arity = ArgumentArity.ZeroOrMore,
            };
            var daily = new Option<int>(["--daily", "-d"], () => EventReactorRules.DefaultDailyCount,
                $"Daily reward count per character (1 to {EventReactorRules.MaxDailyCount}).");
            var minutes = new Option<int>(["--minutes", "-m"], () => EventReactorRules.DefaultMinutes,
                $"Window length in minutes (1 to {EventReactorRules.MaxMinutes}).");

            AddArgument(eventId);
            AddArgument(fields);
            AddOption(daily);
            AddOption(minutes);
            this.SetHandler<InvocationContext, int, string[], int, int>(Handle, eventId, fields, daily, minutes);
        }

        private void Handle(InvocationContext ctx, int eventId, string[] fields, int daily, int minutes) {
            if (Start(session, eventId, fields, daily, minutes, DateTime.Now, out string message)) {
                ctx.Console.Out.WriteLine(message);
                ctx.ExitCode = 0;
            } else {
                ctx.Console.Error.WriteLine(message);
                ctx.ExitCode = 1;
            }
        }
    }

    private class StopCommand : Command {
        private readonly GameSession session;

        public StopCommand(GameSession session) : base("stop", "Stop the running Reactor game event on this channel.") {
            AddAlias("end");
            this.session = session;

            var eventId = new Argument<int>("eventId", () => 0, "Reactor game event id to stop (0 for the running Reactor event).");
            AddArgument(eventId);
            this.SetHandler<InvocationContext, int>(Handle, eventId);
        }

        private void Handle(InvocationContext ctx, int eventId) {
            if (Stop(session, eventId, out string message)) {
                ctx.Console.Out.WriteLine(message);
                ctx.ExitCode = 0;
            } else {
                ctx.Console.Error.WriteLine(message);
                ctx.ExitCode = 1;
            }
        }
    }

    public static bool Start(GameSession session, int eventId, IReadOnlyList<string> fields, int dailyCount, int minutes, DateTime now, out string message) {
        if (minutes <= 0 || minutes > EventReactorRules.MaxMinutes) {
            message = $"Minutes must be between 1 and {EventReactorRules.MaxMinutes}.";
            return false;
        }
        if (dailyCount <= 0 || dailyCount > EventReactorRules.MaxDailyCount) {
            message = $"Daily count must be between 1 and {EventReactorRules.MaxDailyCount}.";
            return false;
        }
        if (session.FindEvent(GameEventType.reactor).FirstOrDefault() is { } live) {
            message = $"Reactor event {live.Id} is live until {live.Metadata.EndTime:yyyy-MM-dd HH:mm}.";
            return false;
        }
        if (!EventReactorRules.ValidateEventId(eventId, session.TableMetadata.ReactorTable, out message)) {
            return false;
        }
        if (session.FindEvent(eventId) is { } conflict) {
            message = $"Game event {conflict.Id} ({conflict.Metadata.Type}) is already live on this channel.";
            return false;
        }
        int[]? parsedFields = EventReactorRules.ParseFields(fields, session.Field?.MapId ?? 0, out message);
        if (parsedFields == null) {
            return false;
        }

        GameEventMetadata window = EventReactorRules.Window(eventId, parsedFields, dailyCount, now, minutes);
        session.RemoveEvent(window.Id);
        session.AddEvent(new GameEvent(window), expire: true);
        message = $"Reactor event {window.Id} (fields {string.Join(", ", parsedFields)}, daily {dailyCount}) runs for {minutes} minutes until {window.EndTime:yyyy-MM-dd HH:mm}.";
        return true;
    }

    public static bool Stop(GameSession session, int eventId, out string message) {
        if (eventId < 0) {
            message = "Event id must be non-negative.";
            return false;
        }
        IList<GameEvent> live = session.FindEvent(GameEventType.reactor);
        if (eventId == 0) {
            if (live.Count == 0) {
                message = "No Reactor event is live on this channel.";
                return false;
            }
            int[] ids = live.Select(ev => ev.Id).ToArray();
            foreach (int id in ids) {
                session.RemoveEvent(id);
            }
            message = $"Stopped Reactor event {string.Join(", ", ids)} on this channel.";
            return true;
        }

        if (live.FirstOrDefault(ev => ev.Id == eventId) is not { } target) {
            message = $"Reactor event {eventId} is not live on this channel.";
            return false;
        }
        session.RemoveEvent(target.Id);
        message = $"Stopped Reactor event {target.Id} on this channel.";
        return true;
    }
}
