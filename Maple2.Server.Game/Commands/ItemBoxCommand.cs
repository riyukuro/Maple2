using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Model.Game.Event;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Commands;

// ItemBox testing: "itembox start [minutes] [id]" opens an ItemBox event window on this channel for N minutes from a
// KR GameEvent.xml row (620001-620004, default 620004) without a re-ingest. Loaded sessions receive GameEventPacket.Add
// so clients register the ItemBoxEventContext for its field (2000064) and open uiitemeventopenboxdialog, and
// EventRewardHandler.HandleOpenEventBox serves EventReward 2 until the window expires (GameServer.SendEventEdges sends
// GameEventPacket.Remove) or "itembox end" runs. Gated by AdminPermissions.Debug like the other test GM commands.
public class ItemBoxCommand : GameCommand {
    public ItemBoxCommand(GameSession session) : base(AdminPermissions.Debug, "itembox", "Open or close an ItemBox event window on this channel.") {
        AddCommand(new StartCommand(session));
        AddCommand(new EndCommand(session));
    }

    private class StartCommand : Command {
        private readonly GameSession session;

        public StartCommand(GameSession session) : base("start", "Open a KR ItemBox event window on this channel for <minutes> (default 30).") {
            this.session = session;

            var minutes = new Argument<int>("minutes", () => EventItemBoxRules.DefaultMinutes, "Window length in minutes (1 to 1440).");
            var id = new Argument<int>("id", () => 0, "KR ItemBox event id (620001-620004; 0 for 620004).");
            AddArgument(minutes);
            AddArgument(id);
            this.SetHandler<InvocationContext, int, int>(Handle, minutes, id);
        }

        private void Handle(InvocationContext ctx, int minutes, int id) {
            if (Start(session, minutes, id, DateTime.Now, out string message)) {
                ctx.Console.Out.WriteLine(message);
                ctx.ExitCode = 0;
            } else {
                ctx.Console.Error.WriteLine(message);
                ctx.ExitCode = 1;
            }
        }
    }

    private class EndCommand : Command {
        private readonly GameSession session;

        public EndCommand(GameSession session) : base("end", "Close the running ItemBox event window on this channel.") {
            this.session = session;
            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext ctx) {
            if (End(session, out string message)) {
                ctx.Console.Out.WriteLine(message);
                ctx.ExitCode = 0;
            } else {
                ctx.Console.Error.WriteLine(message);
                ctx.ExitCode = 1;
            }
        }
    }

    public static bool Start(GameSession session, int minutes, int id, DateTime now, out string message) {
        if (minutes <= 0 || minutes > EventItemBoxRules.MaxMinutes) {
            message = $"Minutes must be between 1 and {EventItemBoxRules.MaxMinutes}.";
            return false;
        }
        if (session.FindEvent(GameEventType.ItemBox).FirstOrDefault() is { } live) {
            message = $"ItemBox event {live.Id} is live until {live.Metadata.EndTime:yyyy-MM-dd HH:mm}.";
            return false;
        }
        if (EventItemBoxRules.Pick(id, out message) is not var (pickedId, spec)) {
            return false;
        }
        if (!session.ItemMetadata.TryGet(spec.BoxItemId, out ItemMetadata? boxItem)) {
            message = $"ItemBox {pickedId} box item {spec.BoxItemId} is not in item data.";
            return false;
        }

        ItemBox? tableBox = session.ServerTableMetadata.GameEventTable.Entries.TryGetValue(pickedId, out GameEventMetadata? tableRow)
            && tableRow.Data is ItemBox existing ? existing : null;
        ItemBox box = EventItemBoxRules.Build(pickedId, spec, tableBox, boxItem.Name);
        GameEventMetadata window = EventItemBoxRules.Window(pickedId, box, now, minutes);
        session.RemoveEvent(window.Id);
        session.AddEvent(new GameEvent(window), expire: true);
        message = $"ItemBox event {window.Id} (field {box.FieldId}, box {box.BoxItemId}) runs for {minutes} minutes until {window.EndTime:yyyy-MM-dd HH:mm}.";
        return true;
    }

    public static bool End(GameSession session, out string message) {
        if (session.FindEvent(GameEventType.ItemBox).FirstOrDefault() is not { } live) {
            message = "No ItemBox event is live on this channel.";
            return false;
        }
        session.RemoveEvent(live.Id);
        message = $"Ended ItemBox event {live.Id} on this channel.";
        return true;
    }
}
