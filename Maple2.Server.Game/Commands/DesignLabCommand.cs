using System.CommandLine;
using System.CommandLine.Invocation;
using System.Diagnostics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Commands;

// /designlab opens the player's design lab (GameSession.EnterDesignLab), /designlab leave goes back. Every account has
// the command; DESIGN_LAB decides who the lab takes (DesignLabRules.EntryRefusal). In the owner's own room
// /designlab cube|fill|uncube build on the room's cube layer as the room's script does (DesignLabCubes).
public class DesignLabCommand : GameCommand {
    private readonly GameSession session;

    public DesignLabCommand(GameSession session) : base(AdminPermissions.None, "designlab", "Open your design lab room.") {
        this.session = session;
        AddCommand(new LeaveCommand(session));
        AddCommand(new CubeCommand(session, "cube", "Place a cube: item x y z [rotation]."));
        AddCommand(new CubeCommand(session, "fill", "Fill a box with cubes: item x1 y1 z1 x2 y2 z2 [rotation]."));
        AddCommand(new CubeCommand(session, "uncube", "Remove the cube at x y z, or every cube."));
        this.SetHandler<InvocationContext>(Handle);
    }

    private void Handle(InvocationContext context) {
        if (session.Field is { } field && field.DesignLabOwner == session.CharacterId) {
            session.Send(NoticePacket.Message("You are in your design lab. /designlab leave goes back."));
            return;
        }
        DesignLabRules.Refusal refusal = session.EnterDesignLab(Target.DesignLab, Target.DesignLabRooms);
        if (refusal != DesignLabRules.Refusal.None) {
            session.Send(NoticePacket.Message(DesignLabRules.Message(refusal)));
        }
    }

    private class LeaveCommand : Command {
        private readonly GameSession session;

        public LeaveCommand(GameSession session) : base("leave", "Leave your design lab room.") {
            this.session = session;
            this.SetHandler<InvocationContext>(Handle);
        }

        private void Handle(InvocationContext context) {
            if (!session.LeaveDesignLab()) {
                session.Send(NoticePacket.Message("You are not in a design lab."));
            }
        }
    }

    private class CubeCommand : Command {
        private readonly GameSession session;

        public CubeCommand(GameSession session, string name, string description) : base(name, description) {
            this.session = session;
            var numbers = new Argument<int[]>("numbers", () => [], "Item id, cells and rotation.");
            AddArgument(numbers);
            this.SetHandler<InvocationContext, int[]>(Handle, numbers);
        }

        private void Handle(InvocationContext context, int[] numbers) {
            if (session.Field is not { DesignLabCubes: { } cubes } field || field.DesignLabOwner != session.CharacterId) {
                session.Send(NoticePacket.Message("Cubes are built in your own design lab."));
                return;
            }
            int by = field.DesignLabActorId;
            DesignLabCubes.Result result;
            switch (Name, numbers.Length) {
                case ("cube", 4 or 5):
                    result = cubes.Place(numbers[0], numbers[1], numbers[2], numbers[3], numbers.Length == 5 ? numbers[4] : 0, by, out PlotCube? cube);
                    if (cube != null) {
                        session.Send(NoticePacket.Message($"Cube {cube.Id} placed ({cubes.Count} in the room)."));
                        return;
                    }
                    break;
                case ("fill", 7 or 8):
                    long start = Stopwatch.GetTimestamp();
                    result = cubes.Fill(numbers[0], numbers[1], numbers[2], numbers[3], numbers[4], numbers[5], numbers[6], numbers.Length == 8 ? numbers[7] : 0,
                        out int placed);
                    double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (result is DesignLabCubes.Result.Placed or DesignLabCubes.Result.Cap) {
                        string capped = result == DesignLabCubes.Result.Cap ? " (cap reached)" : string.Empty;
                        session.Send(NoticePacket.Message($"{placed} cubes placed in {ms:0.0} ms{capped} ({cubes.Count} in the room)."));
                        return;
                    }
                    break;
                case ("uncube", 0):
                    session.Send(NoticePacket.Message($"{cubes.Clear(by)} cubes removed."));
                    return;
                case ("uncube", 3):
                    result = cubes.RemoveAt(numbers[0], numbers[1], numbers[2], by);
                    if (result == DesignLabCubes.Result.Removed) {
                        session.Send(NoticePacket.Message($"Cube removed ({cubes.Count} in the room)."));
                        return;
                    }
                    break;
                default:
                    session.Send(NoticePacket.Message(Description ?? Name));
                    return;
            }
            session.Send(NoticePacket.Message(DesignLabCubes.Message(result)));
        }
    }
}
