using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Commands;

// The tables of prices, costs, limits and experience (BalanceRows), read again while the server runs.
public class BalanceCommand : GameCommand {
    private readonly GameSession session;

    public BalanceCommand(GameSession session) : base(AdminPermissions.Admin, "balance", "The server's tables of prices, costs and limits.") {
        this.session = session;
        var reload = new Command("reload", "Read them again from the database, on every channel.");
        reload.SetHandler<InvocationContext>(Reload);
        AddCommand(reload);
    }

    private void Reload(InvocationContext ctx) {
        try {
            AdminResponse response = session.World.Admin(new AdminRequest { RequesterId = session.CharacterId, BalanceReload = new AdminRequest.Types.BalanceReload() });
            if (!string.IsNullOrEmpty(response.Message)) {
                ctx.Console.Out.WriteLine(response.Message.TrimEnd());
            }
            if (response.Error != 0) {
                ctx.ExitCode = 1;
                return;
            }
            ctx.Console.Out.WriteLine("The balance tables are read again.");
        } catch (Exception ex) {
            ctx.Console.Out.WriteLine($"Error: {ex.Message}");
            ctx.ExitCode = 1;
        }
    }
}
