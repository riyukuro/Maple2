using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.IO;
using System.Text;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;

namespace Maple2.Server.Game.Commands;

// Field war debugging: "field-war list" shows the wars of table/fieldwardata.xml, "field-war start <id>" asks the World
// server to open one now the way a run of its time event does, so every eligible player gets the side popup announce
// (FieldWar mode 0) and the war closes after its event's lifetime.
public class FieldWarCommand : GameCommand {
    public FieldWarCommand(GameSession session) : base(AdminPermissions.Debug, "field-war", "Field war debugging.") {
        AddAlias("fieldwar");
        AddCommand(new ListCommand(session));
        AddCommand(new StartCommand(session));
    }

    private class ListCommand : Command {
        private readonly GameSession session;

        public ListCommand(GameSession session) : base("list", "List the field wars.") {
            this.session = session;
            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext ctx) {
            IReadOnlyDictionary<int, FieldWarMetadata>? wars = session.ServerTableMetadata.TimeEventTable.FieldWar;
            if (wars == null || wars.Count == 0) {
                ctx.Console.Out.WriteLine("No field wars found in metadata.");
                return;
            }
            var sb = new StringBuilder();
            sb.AppendLine($"{"ID",-6} {"Group",-6} {"Map",-10} Reward");
            foreach (FieldWarMetadata war in wars.Values.OrderBy(war => war.Id)) {
                sb.AppendLine($"{war.Id,-6} {war.GroupId,-6} {war.MapId,-10} {war.RewardId}");
            }
            ctx.Console.Out.WriteLine(sb.ToString());
            ctx.ExitCode = 0;
        }
    }

    private class StartCommand : Command {
        private readonly GameSession session;

        public StartCommand(GameSession session) : base("start", "Open a field war now as its time event does (announce on every channel).") {
            this.session = session;

            var fieldWarId = new Argument<int>("id", "Field war id (from 'field-war list').");
            AddArgument(fieldWarId);
            this.SetHandler<InvocationContext, int>(Handle, fieldWarId);
        }

        private void Handle(InvocationContext ctx, int fieldWarId) {
            if (session.ServerTableMetadata.TimeEventTable.FieldWar?.ContainsKey(fieldWarId) != true) {
                ctx.Console.Error.WriteLine($"Unknown field war id: {fieldWarId}. Use 'field-war list' to see valid ids.");
                ctx.ExitCode = 1;
                return;
            }

            TimeEventResponse response = session.World.TimeEvent(new TimeEventRequest {
                StartFieldWar = new TimeEventRequest.Types.StartFieldWar { FieldWarId = fieldWarId },
            });
            switch (response.Error) {
                case 0:
                    ctx.Console.Out.WriteLine($"Opened field war {fieldWarId} on every channel.");
                    ctx.ExitCode = 0;
                    return;
                case 2: // TimeEventRules.StartError.Alive (World)
                    ctx.Console.Error.WriteLine("A field war is open already.");
                    ctx.ExitCode = 1;
                    return;
                default:
                    ctx.Console.Error.WriteLine($"The World server did not open field war {fieldWarId} (error {response.Error}).");
                    ctx.ExitCode = 1;
                    return;
            }
        }
    }
}
