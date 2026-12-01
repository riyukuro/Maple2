using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using Maple2.Model.Enum;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Game.Commands;

// Shows a player's crowd control as the server holds it: the state and sub state the client last reported, and the
// stun, confusion, silence and no-fly effects held (PlayerControlRules).
// The lines go to the server log too, so a test run can read them.
public class CcCommand : GameCommand {
    private static readonly ILogger Logger = Log.Logger.ForContext<CcCommand>();
    private readonly GameSession session;

    public CcCommand(GameSession session) : base(AdminPermissions.Debug, "cc", "Show a player's state and crowd control effects.") {
        this.session = session;

        var target = new Option<string>(["--target", "-t"], () => string.Empty, "Target player by name; default yourself.");
        AddOption(target);
        this.SetHandler<InvocationContext, string>(Handle, target);
    }

    private void Handle(InvocationContext ctx, string target) {
        if (session.Field is null) {
            return;
        }
        FieldPlayer? player = string.IsNullOrEmpty(target) ? session.Player : session.Field.GetPlayers().Values
            .FirstOrDefault(other => string.Equals(other.Value.Character.Name, target, StringComparison.OrdinalIgnoreCase));
        if (player is null) {
            ctx.Console.Error.WriteLine($"Player {target} not found on this map.");
            ctx.ExitCode = 1;
            return;
        }

        PlayerControlRules.Held held = PlayerControlRules.Of(player.Buffs.EnumerateBuffs());
        foreach (string line in PlayerControlRules.Describe(player.Value.Character.Name, player.State, player.SubState, held, PlayerControlRules.Refuse)) {
            ctx.Console.Out.WriteLine(line);
            Logger.Information("cc {Line}", line);
        }
        ctx.ExitCode = 0;
    }
}
