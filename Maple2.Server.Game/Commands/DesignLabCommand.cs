using System.CommandLine;
using System.CommandLine.Invocation;
using System.Diagnostics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Packets;
using Maple2.Database.Storage;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Manager.Field.DesignLab;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Commands;

// /designlab opens the player's design lab (GameSession.EnterDesignLab), /designlab leave goes back. Every account has
// the command; DESIGN_LAB decides who the lab takes (DesignLabRules.EntryRefusal). In the owner's own room
// /designlab cube|fill|uncube build on the room's cube layer as the room's script does (DesignLabCubes), and
// /designlab projects|save|saveas|load|start|stop|rename|delete use the room's projects as the GameMaker dialog's
// requests do (DesignLabProjects).
public class DesignLabCommand : GameCommand {
    private readonly GameSession session;

    public DesignLabCommand(GameSession session) : this(session, null) { }

    // banWords: the ban word check for project names and the room's script lines (none: nothing is banned).
    public DesignLabCommand(GameSession session, BanWordStorage? banWords) : base(AdminPermissions.None, "designlab", "Open your design lab room.") {
        this.session = session;
        Func<string, bool> banned = banWords == null ? _ => false : banWords.ContainsBannedWord;
        AddCommand(new LeaveCommand(session));
        AddCommand(new CubeCommand(session, "cube", "Place a cube: item x y z [rotation 0, 90, 180 or 270]."));
        AddCommand(new CubeCommand(session, "fill", "Fill a box with cubes: item x1 y1 z1 x2 y2 z2 [rotation 0, 90, 180 or 270]."));
        AddCommand(new CubeCommand(session, "uncube", "Remove the cube at x y z, or every cube."));
        AddCommand(new ProjectCommand(session, banned, "projects", "List your projects."));
        AddCommand(new ProjectCommand(session, banned, "save", "Save the room to the project it holds: [name] (a new project when it holds none)."));
        AddCommand(new ProjectCommand(session, banned, "saveas", "Save the room as a new project: name."));
        AddCommand(new ProjectCommand(session, banned, "load", "Load a project: id."));
        AddCommand(new ProjectCommand(session, banned, "start", "Reset the room to the project and run its script."));
        AddCommand(new ProjectCommand(session, banned, "stop", "Stop the script; your cubes stay."));
        AddCommand(new ProjectCommand(session, banned, "rename", "Rename a project: id name."));
        AddCommand(new ProjectCommand(session, banned, "delete", "Delete a project: id."));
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
                    if (result == DesignLabCubes.Result.Placed) {
                        session.Send(NoticePacket.Message($"{placed} cubes placed in {ms:0.0} ms ({cubes.Count} in the room)."));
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

    private class ProjectCommand : Command {
        private readonly GameSession session;
        private readonly Func<string, bool> banned;

        public ProjectCommand(GameSession session, Func<string, bool> banned, string name, string description) : base(name, description) {
            this.session = session;
            this.banned = banned;
            var words = new Argument<string[]>("words", () => [], "Project id and name.");
            AddArgument(words);
            this.SetHandler<InvocationContext, string[]>(Handle, words);
        }

        private void Handle(InvocationContext context, string[] words) {
            long id = words.Length > 0 && long.TryParse(words[0], out long parsed) ? parsed : 0;
            string rest = string.Join(' ', words.Skip(1));
            switch (Name) {
                case "projects":
                    if (DesignLabProjects.List(session, banned, out IList<UgdProject> projects, out DesignLabRoom? room) != DesignLabProjects.Code.Ok) return;
                    if (projects.Count == 0) {
                        session.Send(NoticePacket.Message("No projects yet. /designlab saveas <name> keeps the room."));
                        return;
                    }
                    foreach (UgdProject project in projects) {
                        string held = room?.Project?.Id == project.Id ? " (in the room)" : string.Empty;
                        session.Send(NoticePacket.Message($"{project.Id} ({project.Name}): {project.CubeCount} cubes, script {project.ScriptBytes} bytes, version {project.Version}{held}"));
                    }
                    return;
                case "save":
                    DesignLabProjects.Save(session, banned, session.Field?.DesignLab?.Project?.Id ?? 0, string.Join(' ', words), null, out _);
                    return;
                case "saveas":
                    DesignLabProjects.Save(session, banned, 0, string.Join(' ', words), null, out _);
                    return;
                case "load" when id > 0:
                    DesignLabProjects.Load(session, banned, id, out _);
                    return;
                case "start":
                    DesignLabProjects.Start(session, banned);
                    return;
                case "stop":
                    DesignLabProjects.Stop(session, banned);
                    return;
                case "rename" when id > 0:
                    DesignLabProjects.Rename(session, banned, id, rest);
                    return;
                case "delete" when id > 0:
                    DesignLabProjects.Delete(session, banned, id);
                    return;
                default:
                    session.Send(NoticePacket.Message(Description ?? Name));
                    return;
            }
        }
    }
}
