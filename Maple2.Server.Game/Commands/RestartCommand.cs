using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Commands;

// A planned restart (the World's RestartPlans): announced to every player, and at its time the login closes and every
// player is sent away, also the staff. Given again, it moves the announced one.
public class RestartCommand : GameCommand {
    private const int CANCEL = 0, SET = 1, STATUS = 2;

    private readonly GameSession session;

    public RestartCommand(GameSession session) : base(AdminPermissions.Admin, "restart", "Announce a server restart in <minutes>; given again, move it.") {
        this.session = session;

        var minutes = new Argument<int>("minutes", "Minutes until the players are sent away.");
        var down = new Option<int>(["--down", "-d"], () => 10, "Minutes the server is expected to be down.");
        var reason = new Argument<string[]>("reason", () => ["Maintenance"], "What the players read.");
        AddArgument(minutes);
        AddArgument(reason);
        AddOption(down);
        this.SetHandler<InvocationContext, int, int, string[]>((ctx, at, off, why) => Ask(ctx, new AdminRequest.Types.Restart {
            Action = SET,
            Minutes = at,
            DownMinutes = off,
            Reason = string.Join(' ', why),
        }), minutes, down, reason);

        var cancel = new Command("cancel", "Take the announced restart back; once the server is down for it, open the login again.");
        cancel.SetHandler<InvocationContext>(ctx => Ask(ctx, new AdminRequest.Types.Restart { Action = CANCEL }));
        AddCommand(cancel);
        var status = new Command("status", "The announced restart.");
        status.SetHandler<InvocationContext>(ctx => Ask(ctx, new AdminRequest.Types.Restart { Action = STATUS }));
        AddCommand(status);
    }

    private void Ask(InvocationContext ctx, AdminRequest.Types.Restart request) {
        try {
            AdminResponse response = session.World.Admin(new AdminRequest { RequesterId = session.CharacterId, Restart = request });
            if (!string.IsNullOrEmpty(response.Message)) {
                ctx.Console.Out.WriteLine(response.Message.TrimEnd());
            }
            if (response.Error == 0) {
                ctx.Console.Out.WriteLine(Describe(response.Restart));
            }
        } catch (Exception ex) {
            ctx.Console.Out.WriteLine($"Error: {ex.Message}");
        }
    }

    internal static string Describe(RestartState? plan) {
        if (plan == null || plan.PlanId.Length == 0) {
            return "No restart is announced.";
        }
        string time = DateTimeOffset.FromUnixTimeMilliseconds(plan.Due).ToLocalTime().ToString("yyyy-MM-dd HH:mm");
        string down = $"down for about {plan.DownSeconds / 60} min: {plan.Reason}";
        return plan.Now ? $"The server is down for its restart since {time}, {down}" : $"Restart at {time}, {down}";
    }
}
