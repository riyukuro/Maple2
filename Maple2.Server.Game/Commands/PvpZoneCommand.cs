using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using SetPvpZone = Maple2.Server.Game.Trigger.Helpers.Trigger.SetPvpZone;

namespace Maple2.Server.Game.Commands;

// PvP zone testing: "pvp-zone start [guild]" starts the team (set_pvp_zone type 3, Treasure Island) or guild battle
// (type 4, the guild arena) zone of the map's own script now, with the script's boxes, times and effect, so one
// player can see the zone's dialogs. In a guild zone the player's guild is guild A and the optional guild id guild B
// (0: nobody); the zone's own rules then run it. The matchmaking and the script's own start stay as they are.
public class PvpZoneCommand : GameCommand {
    public PvpZoneCommand(GameSession session) : base(AdminPermissions.Debug, "pvp-zone", "PvP zone testing.") {
        AddAlias("pvpzone");
        AddCommand(new StartCommand(session));
    }

    private class StartCommand : Command {
        private readonly GameSession session;

        public StartCommand(GameSession session) : base("start", "Start this map's team or guild PvP zone now with you in it.") {
            this.session = session;

            var guild = new Argument<long>("guild", () => 0, "Guild battle only: the other guild's id (0: none).");
            AddArgument(guild);
            this.SetHandler<InvocationContext, long>(Handle, guild);
        }

        private void Handle(InvocationContext ctx, long otherGuildId) {
            if (Start(session, otherGuildId, out string message)) {
                ctx.Console.Out.WriteLine(message);
                ctx.ExitCode = 0;
            } else {
                ctx.Console.Error.WriteLine(message);
                ctx.ExitCode = 1;
            }
        }
    }

    public static bool Start(GameSession session, long otherGuildId, out string message) {
        FieldManager? field = session.Field;
        if (field == null) {
            message = "Not in a field.";
            return false;
        }
        // Starting a zone replaces the field's zone: a running one (the map script's, or an earlier start) is left alone.
        if (field.PvpZone is { Ended: false } running) {
            message = $"The PvP zone of box {running.BoxId} is still running.";
            return false;
        }
        (FieldTrigger Trigger, SetPvpZone Action)? found = field.EnumerateTrigger()
            .Select(trigger => (Trigger: trigger, Action: trigger.PvpZoneAction(3, 4)))
            .Where(entry => entry.Action != null)
            .Select(entry => ((FieldTrigger Trigger, SetPvpZone Action)?) (entry.Trigger, entry.Action!))
            .FirstOrDefault();
        if (found is not { } entry) {
            message = $"Map {field.MapId} has no team or guild PvP zone script.";
            return false;
        }
        long guildId = session.Guild.Id;
        if (entry.Action.Type == 4 && guildId == 0) {
            message = "A guild battle needs you in a guild.";
            return false;
        }

        entry.Action.Execute(entry.Trigger.Context);
        IPvpZoneField? zone = field.PvpZone;
        if (zone == null || zone.BoxId != entry.Action.BoxId || zone.Ended) {
            message = $"The zone of box {entry.Action.BoxId} did not start.";
            return false;
        }
        if (zone is GuildPvpZoneField guildZone) {
            if (!guildZone.SetGuilds(guildId, otherGuildId)) {
                message = $"The guild zone of box {entry.Action.BoxId} has its guilds already.";
                return false;
            }
            message = $"Guild battle zone of box {entry.Action.BoxId} started: guild {guildId} against guild {otherGuildId}.";
            return true;
        }
        message = $"Team zone of box {entry.Action.BoxId} started: stand in box {entry.Action.BoxId} before the countdown ends.";
        return true;
    }
}
