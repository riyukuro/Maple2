using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util.Sync;

namespace Maple2.Server.Game.Commands;

public class HomeCommand : GameCommand {
    public const int DefaultPlotDays = 30;
    public const int MaxPlotDays = 365;

    public HomeCommand(GameSession session, TableMetadataStorage tableMetadata) : base(AdminPermissions.Debug, "home", "Home commands.") {
        AddCommand(new ExpCommand(session, tableMetadata));
        AddCommand(new LevelCommand(session));
        AddCommand(new SetExpCommand(session));
        AddCommand(new PlotCommand(session));
    }

    private class ExpCommand : Command {
        private readonly GameSession session;
        private readonly TableMetadataStorage tableMetadata;

        public ExpCommand(GameSession session, TableMetadataStorage tableMetadata) : base("exp", "Set home decoration exp.") {
            this.session = session;
            this.tableMetadata = tableMetadata;

            var exp = new Argument<int>("exp", "Decoration exp.");

            AddArgument(exp);
            this.SetHandler<InvocationContext, int>(Handle, exp);
        }

        private void Handle(InvocationContext context, int exp) {
            Home home = session.Player.Value.Home;
            home.GainExp(exp, tableMetadata.MasteryUgcHousingTable.Entries);
            session.Send(CubePacket.DesignRankReward(home));
        }
    }

    private class LevelCommand : Command {
        private readonly GameSession session;

        public LevelCommand(GameSession session) : base("level", "Set home decoration level.") {
            this.session = session;

            var level = new Argument<int>("level", "Decoration level.");

            AddArgument(level);
            this.SetHandler<InvocationContext, int>(Handle, level);
        }

        private void Handle(InvocationContext context, int level) {
            if (!session.TableMetadata.MasteryUgcHousingTable.Entries.ContainsKey(level)) {
                context.Console.Error.WriteLine($"There is no home decoration level {level}.");
                context.ExitCode = 1;
                return;
            }
            Home home = session.Player.Value.Home;
            home.DecorationLevel = level;
            session.Send(CubePacket.DesignRankReward(home));
        }
    }

    private class SetExpCommand : Command {
        private readonly GameSession session;

        public SetExpCommand(GameSession session) : base("setexp", "Set home decoration exp.") {
            this.session = session;

            var exp = new Argument<int>("exp", "Decoration exp.");

            AddArgument(exp);
            this.SetHandler<InvocationContext, int>(Handle, exp);
        }

        private void Handle(InvocationContext context, int exp) {
            if (exp < 0) {
                context.Console.Error.WriteLine("The home decoration exp cannot be negative.");
                context.ExitCode = 1;
                return;
            }
            Home home = session.Player.Value.Home;
            home.DecorationExp = exp;
            session.Send(CubePacket.DesignRankReward(home));
        }
    }

    private class PlotCommand : Command {
        private readonly GameSession session;

        public PlotCommand(GameSession session) : base("plot", "Contract an open outdoor plot on this map without paying, or 'clear' to release it.") {
            this.session = session;

            var number = new Argument<int>("number", () => 0, "Plot number (0 for the lowest open plot on this map).");
            var days = new Argument<int>("days", () => DefaultPlotDays, "Contract length in days (1 to 365).");
            AddArgument(number);
            AddArgument(days);
            AddCommand(new ClearPlotCommand(session));
            this.SetHandler<InvocationContext, int, int>(Handle, number, days);
        }

        private void Handle(InvocationContext context, int number, int days) {
            if (GrantPlot(session, number, days, out string message)) {
                context.Console.Out.WriteLine(message);
                context.ExitCode = 0;
            } else {
                context.Console.Error.WriteLine(message);
                context.ExitCode = 1;
            }
        }
    }

    private class ClearPlotCommand : Command {
        private readonly GameSession session;

        public ClearPlotCommand(GameSession session) : base("clear", "Release the current character's outdoor plot contract.") {
            this.session = session;
            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext context) {
            if (ClearPlot(session, out string message)) {
                context.Console.Out.WriteLine(message);
                context.ExitCode = 0;
            } else {
                context.Console.Error.WriteLine(message);
                context.ExitCode = 1;
            }
        }
    }

    public static bool GrantPlot(GameSession session, int plotNumber, int days, out string message) {
        if (days is <= 0 or > MaxPlotDays) {
            message = $"Days must be between 1 and {MaxPlotDays}.";
            return false;
        }
        if (plotNumber < 0) {
            message = "Plot number must be 0 or greater.";
            return false;
        }
        if (session.Field == null || session.Field is HomeFieldManager) {
            message = "Stand on an outdoor field with plots (such as 2000001).";
            return false;
        }
        if (session.Player.Value.Home.Outdoor is { } owned) {
            message = $"Account already owns outdoor plot {owned.Number} on map {owned.MapId}; use 'home plot clear' first.";
            return false;
        }

        Plot? plot;
        if (plotNumber == 0) {
            // Skip synthetic Plots[0] (liftable-cube placeholder, FieldManager.cs:388-395) and any plot without a DB row.
            plot = session.Field.Plots.Values
                .Where(candidate => candidate.Number > 0 && candidate.Id > 0 && candidate.OwnerId == 0 && candidate.State == PlotState.Open
                    && HomeEditRules.SoldAsOnePlot(candidate.Metadata.Type))
                .OrderBy(candidate => candidate.Number)
                .FirstOrDefault();
            if (plot == null) {
                message = $"No open outdoor plot on map {session.Field.MapId}.";
                return false;
            }
        } else {
            if (!session.Field.Plots.TryGetValue(plotNumber, out plot) || plot.Id <= 0) {
                message = $"Plot {plotNumber} does not exist on map {session.Field.MapId}.";
                return false;
            }
            if (!HomeEditRules.SoldAsOnePlot(plot.Metadata.Type)) {
                message = $"Plot {plotNumber} on map {session.Field.MapId} is a house of apartments, which is not sold.";
                return false;
            }
            if (plot.OwnerId != 0 || plot.State != PlotState.Open) {
                message = $"Plot {plotNumber} on map {session.Field.MapId} is not open.";
                return false;
            }
        }

        using GameStorage.Request db = session.GameStorage.Context();
        PlotInfo? plotInfo = db.BuyPlot(session.PlayerName, session.AccountId, plot, TimeSpan.FromDays(days));
        if (plotInfo == null) {
            message = $"Failed to contract plot {plot.Number} on map {session.Field.MapId}.";
            return false;
        }
        if (!session.Field.UpdatePlotInfo(plotInfo)) {
            message = $"Failed to update plot {plotInfo.Number} on map {session.Field.MapId}.";
            return false;
        }

        session.Field.Broadcast(CubePacket.BuyPlot(plotInfo));
        session.Housing.SetPlot(plotInfo);
        // As a purchase does with the empty house of its dialog (RequestCube 2): the client takes the owner of a plot for
        // the owner of a home, and never asks to make one.
        session.Housing.InitHomeForConcept(-1);
        session.World.TellPlotChange(new FieldPlotRequest {
            IgnoreChannel = GameServer.GetChannel(),
            MapId = session.Field.MapId,
            PlotNumber = plotInfo.Number,
            UpdatePlot = new FieldPlotRequest.Types.UpdatePlot(),
        });
        message = $"Contracted outdoor plot {plotInfo.Number} on map {plotInfo.MapId} for {days} days.";
        return true;
    }

    public static bool ClearPlot(GameSession session, out string message) {
        if (session.Player.Value.Home.Outdoor == null) {
            message = "Account does not own an outdoor plot.";
            return false;
        }
        long ownerId = session.AccountId;
        PlotInfo? forfeited = session.Housing.ForfeitPlot();
        if (forfeited == null) {
            message = "Failed to release outdoor plot.";
            return false;
        }

        // Restore the plot directly to PlotState.Open (skipping the 3-day Pending lockout) and reuse the shared
        // field plot-return path to remove cubes, walk space, interact/portal entities and stale name on this channel.
        using (GameStorage.Request db = session.GameStorage.Context()) {
            db.SetPlotOpen(forfeited.Id);
        }

        if (session.FindField(forfeited.MapId, out FieldManager? fieldManager)) {
            void ResetFieldPlot() =>
                fieldManager.ReturnPlotOnField(forfeited.Number, forfeit: true, previousOwnerId: ownerId, broadcastForfeit: false);

            if (session.Field == fieldManager) {
                ResetFieldPlot();
            } else {
                fieldManager.RunOnField(ResetFieldPlot);
            }
        }

        session.World.TellPlotChange(new FieldPlotRequest {
            IgnoreChannel = GameServer.GetChannel(),
            MapId = forfeited.MapId,
            PlotNumber = forfeited.Number,
            UpdatePlot = new FieldPlotRequest.Types.UpdatePlot(),
        });
        message = $"Released outdoor plot {forfeited.Number} on map {forfeited.MapId}.";
        return true;
    }
}
