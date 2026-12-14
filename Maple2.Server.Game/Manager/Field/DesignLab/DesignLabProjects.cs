using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Game.Manager.Field.DesignLab;

// The design lab's projects (UgdProjectRules) from its owner's room: list, save, load, Start, Stop, rename and delete.
// The GameMaker dialog's Ugd requests (UgdHandler, subs 0x20-0x26) and the /designlab project commands both come here,
// on the field thread. Only the room's owner, in its own GameMaker room, may use them; every answer also goes to that
// player as a notice line. A project is the account's: another account's id is not found.
//
// A save keeps the owner's hand-placed cubes and the room's script (DesignLabRoom.Script, or the text the request
// carries). A load puts the project's cubes in place of the room's and holds its script; Start goes back to the held
// project and plays its script; Stop ends the script and takes what it made, the owner's cubes stay.
public static class DesignLabProjects {
    // The answer of a request (UgdPacket's result byte). 1-6 are UgdProjectRules.Error.
    public enum Code : byte {
        Ok = 0,
        Name = 1,
        Script = 2,
        Cubes = 3,
        Full = 4,
        NotFound = 5,
        Failed = 6,
        // Not in your own design lab room.
        NotYourLab = 7,
        // Start before a project was loaded or saved.
        NoProject = 8,
        // Start's script was refused or stopped with an error (too soon, a Lua error): the notice says which.
        ScriptError = 9,
        // A load sooner than the room's request gap after the last load, Start or Play (the room's "too fast" line).
        TooSoon = 10,
    }

    public static string Message(Code code) => code switch {
        Code.Ok => string.Empty,
        Code.NotYourLab => "Projects are used in your own design lab.",
        Code.NoProject => "Load or save a project first.",
        Code.ScriptError => "The project's script did not start.",
        Code.TooSoon => "Wait a moment and send it again.",
        _ => UgdProjectRules.Message((UgdProjectRules.Error) code),
    };

    // The owner's own GameMaker room, or null.
    public static DesignLabRoom? Room(GameSession session, Func<string, bool> banned) {
        FieldManager? field = session.Field;
        if (field == null || field.DesignLabOwner == 0 || field.DesignLabOwner != session.CharacterId
            || field.FieldInstance?.Type != InstanceType.GameMaker || field.DesignLabCubes == null) {
            return null;
        }
        return field.OpenDesignLab(banned);
    }

    public static Code List(GameSession session, Func<string, bool> banned, out IList<UgdProject> projects, out DesignLabRoom? room) {
        projects = [];
        room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        using GameStorage.Request db = session.GameStorage.Context();
        projects = db.ListUgdProjects(session.AccountId);
        return Code.Ok;
    }

    // id 0: a new project named name. Otherwise project id takes the room's state (and name when one is given). script:
    // the text to keep, or null for the room's (the last one played, or the loaded project's).
    public static Code Save(GameSession session, Func<string, bool> banned, long id, string? name, string? script, out UgdProject? saved) {
        saved = null;
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        // The name's own rules first (UgdProjectRules.Name), so no ban-word scan reads an over-long name.
        if (!string.IsNullOrWhiteSpace(name) && (UgdProjectRules.Name(name) is not { } saveName || banned(saveName))) {
            return Refuse(session, Code.Name);
        }

        using GameStorage.Request db = session.GameStorage.Context();
        saved = db.SaveUgdProject(session.AccountId, id, name, script ?? room.Script, room.Cubes.HandCubes(), out UgdProjectRules.Error error);
        if (saved == null) return Refuse(session, (Code) error);
        room.Saved(saved);
        Notice(session, $"Project {saved.Id} ({saved.Name}) saved: {saved.CubeCount} cubes, script {saved.ScriptBytes} bytes, version {saved.Version}.");
        return Code.Ok;
    }

    public static Code Load(GameSession session, Func<string, bool> banned, long id, out UgdProject? project) {
        project = null;
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        // The room paces it before the read; it already told the owner when too soon.
        if (!room.TryLoad(() => {
                using GameStorage.Request db = session.GameStorage.Context();
                return db.GetUgdProject(session.AccountId, id);
            }, out project, out int put)) {
            return Code.TooSoon;
        }
        if (project == null) return Refuse(session, Code.NotFound);
        Notice(session, $"Project {project.Id} ({project.Name}) loaded: {put} cubes. Start runs it.");
        return Code.Ok;
    }

    public static Code Start(GameSession session, Func<string, bool> banned) {
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        if (room.Project == null) return Refuse(session, Code.NoProject);
        // The room tells the owner why a script did not start.
        return room.Start().Ok ? Code.Ok : Code.ScriptError;
    }

    public static Code Stop(GameSession session, Func<string, bool> banned) {
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        room.Stop();
        Notice(session, "[lab] stopped");
        return Code.Ok;
    }

    public static Code Rename(GameSession session, Func<string, bool> banned, long id, string? name) {
        if (Room(session, banned) == null) return Refuse(session, Code.NotYourLab);
        if (UgdProjectRules.Name(name) is not { } newName || banned(newName)) return Refuse(session, Code.Name);
        using GameStorage.Request db = session.GameStorage.Context();
        UgdProjectRules.Error error = db.RenameUgdProject(session.AccountId, id, name);
        if (error != UgdProjectRules.Error.None) return Refuse(session, (Code) error);
        Notice(session, $"Project {id} renamed.");
        return Code.Ok;
    }

    // The room keeps its cubes and script; a held project that is deleted is no longer held (Start needs another).
    public static Code Delete(GameSession session, Func<string, bool> banned, long id) {
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        using GameStorage.Request db = session.GameStorage.Context();
        UgdProjectRules.Error error = db.DeleteUgdProject(session.AccountId, id);
        if (error != UgdProjectRules.Error.None) return Refuse(session, (Code) error);
        if (room.Project?.Id == id) {
            room.Saved(null);
        }
        Notice(session, $"Project {id} deleted.");
        return Code.Ok;
    }

    private static Code Refuse(GameSession session, Code code) {
        Notice(session, Message(code));
        return code;
    }

    private static void Notice(GameSession session, string text) => session.Send(NoticePacket.Message(text));
}
