using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Validators;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Serilog;

namespace Maple2.Server.Game.Manager.Field.DesignLab;

// The design lab's projects (UgdProjectRules) from its owner's room: list, save, load, Start, Stop, rename and delete;
// and the published ones (UgdPublishRules): publish, browse, play, rate, report, withdraw, and a GM's hide.
// The GameMaker dialog's Ugd requests (UgdHandler, subs 0x20-0x2D) and the /designlab project commands both come here,
// on the field thread. Only the room's owner, in its own GameMaker room, may use them; every answer also goes to that
// player as a notice line. A project is the account's: another account's id is not found.
//
// A save keeps the owner's hand-placed cubes and the room's script (DesignLabRoom.Script, or the text the request
// carries). A load puts the project's cubes in place of the room's and holds its script; Start goes back to the held
// project and plays its script; Stop ends the script and takes what it made, the owner's cubes stay.
public static class DesignLabProjects {
    private static readonly ILogger Logger = Log.Logger.ForContext(typeof(DesignLabProjects));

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
        // Published projects (UgdPublishRules.Error, from TooOften on).
        TooOften = 11,
        Description = 12,
        NotCleared = 13,
        AlreadyRated = 14,
        Score = 15,
        OwnEntry = 16,
        AlreadyReported = 17,
        Reason = 18,
        Hidden = 19,
        // Hide and unhide are a GM's (GmCheck.IsGm).
        NotGm = 20,
        // A save while the room holds another account's published project (it is played, not copied).
        PublishedHeld = 21,
        // A browse search over UgdPublishRules.MaxSearchLength.
        Search = 22,
    }

    public static string Message(Code code) => code switch {
        Code.Ok => string.Empty,
        Code.NotYourLab => "Projects are used in your own design lab.",
        Code.NoProject => "Load or save a project first.",
        Code.ScriptError => "The project's script did not start.",
        Code.TooSoon => "Wait a moment and send it again.",
        Code.NotGm => "Only a GM may hide or unhide a published project.",
        Code.PublishedHeld => "A published project is played, not saved. Load one of your own projects first.",
        Code.Search => $"A search is at most {UgdPublishRules.MaxSearchLength} characters.",
        >= Code.TooOften and <= Code.Hidden => UgdPublishRules.Message(Of(code)),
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
    // An empty text over a project's script: a client with DesignLabScript was given that script and asks before it sends
    // one, so it is an erase. A client without it sends its empty script box for a script it never showed, so the stored
    // script stays, the cubes are saved, and the player is told.
    // An own project the room does not hold is refused: the room's cubes and script are another project's (a client whose
    // held id is old, after a load by command) and would replace it.
    public static Code Save(GameSession session, Func<string, bool> banned, long id, string? name, string? script, out UgdProject? saved) {
        saved = null;
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        if (room.PublishedId != 0) return Refuse(session, Code.PublishedHeld);
        // The name's own rules first (UgdProjectRules.Name), so no ban-word scan reads an over-long name.
        if (!string.IsNullOrWhiteSpace(name) && (UgdProjectRules.Name(name) is not { } saveName || banned(saveName))) {
            return Refuse(session, Code.Name);
        }

        using GameStorage.Request db = session.GameStorage.Context();
        if (id != 0 && room.Project?.Id != id && db.GetUgdProject(session.AccountId, id) is { } other) {
            string holds = room.Project is { } held ? $"project {held.Id} ({held.Name})" : "no project";
            Notice(session, $"Not saved: the room holds {holds}, not project {other.Id} ({other.Name}).");
            return Code.Failed;
        }
        bool kept = false;
        if (id != 0 && script is { Length: 0 } && !session.Extensions.Has(ServerExtension.DesignLabScript)
            && db.GetUgdProject(session.AccountId, id) is { Script.Length: > 0 } stored) {
            script = stored.Script;
            kept = true;
        }
        saved = db.SaveUgdProject(session.AccountId, id, name, script ?? room.Script, room.Cubes.HandCubes(), out UgdProjectRules.Error error);
        if (saved == null) return Refuse(session, (Code) error);
        room.Saved(saved);
        Notice(session, $"Project {saved.Id} ({saved.Name}) saved: {saved.CubeCount} cubes, script {saved.ScriptBytes} bytes, version {saved.Version}.");
        if (kept) {
            Notice(session, "The empty script was not saved: the project keeps its script. To clear it, save a script with only a comment.");
        }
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

    // Publish: the account's project projectId (its saved state, not the room's) as a new version of its entry, with
    // the description. Name and description go through the words check; the storage checks the pace (PublishGap).
    public static Code Publish(GameSession session, Func<string, bool> banned, long projectId, string? description, out UgdPublished? published) {
        published = null;
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        if (UgdPublishRules.Description(description) is not { } text || banned(text)) return Refuse(session, Code.Description);
        using GameStorage.Request db = session.GameStorage.Context();
        UgdProject? project = db.GetUgdProject(session.AccountId, projectId);
        if (project == null) return Refuse(session, Code.NotFound);
        // A name saved before a word was banned is checked again.
        if (banned(project.Name)) return Refuse(session, Code.Name);
        published = db.PublishUgdProject(session.AccountId, projectId, session.PlayerName, text, room.WallClock().ToUniversalTime(),
            out UgdPublishRules.Error error);
        if (published == null) return Refuse(session, From(error));
        Notice(session, $"Project {projectId} ({published.Name}) published as {published.Id}, version {published.Version}.");
        return Code.Ok;
    }

    // The wall clock of the lab room the player is in (a guest's too), else the machine's; in UTC. Browse, rate,
    // report and withdraw need no room of the player's own: a party member rates the run it cleared in the owner's room.
    private static DateTime WallNow(GameSession session) => (session.Field?.DesignLab?.WallClock() ?? DateTime.Now).ToUniversalTime();

    // One page of published projects (UgdPublishRules.Sort; an unknown sort is Newest). Hidden ones are listed only in
    // the account's own (Mine), withdrawn ones nowhere; the authors need not be online. Anywhere.
    public static Code Browse(GameSession session, byte sort, int page, string? search, out UgdBrowsePage? found) {
        found = null;
        if (UgdPublishRules.Search(search) is not { } text) return Refuse(session, Code.Search);
        UgdPublishRules.Sort order = UgdPublishRules.SortOf(sort);
        using GameStorage.Request db = session.GameStorage.Context();
        found = db.BrowseUgdPublished(session.AccountId, session.CharacterId, order, page, text);
        return Code.Ok;
    }

    // Play: published entry id's current version comes into the owner's room as Load does (paced the same), held as
    // its author's project, and Start runs it. A hidden entry is played only by its author or a GM.
    public static Code PlayPublished(GameSession session, Func<string, bool> banned, long id, out UgdPublished? entry) {
        entry = null;
        DesignLabRoom? room = Room(session, banned);
        if (room == null) return Refuse(session, Code.NotYourLab);
        UgdPublished? read = null;
        bool hidden = false;
        if (!room.TryLoad(() => {
                using GameStorage.Request db = session.GameStorage.Context();
                read = db.GetUgdPublished(id);
                hidden = read is { Hidden: true } && read.AccountId != session.AccountId && !GmCheck.IsGm(session.Player.Value.Account.AdminPermissions);
                return hidden ? null : read?.Project;
            }, out UgdProject? project, out int put)) {
            return Code.TooSoon;
        }
        if (hidden) return Refuse(session, Code.Hidden);
        if (project == null || read == null) return Refuse(session, Code.NotFound, UgdPublishRules.Message(UgdPublishRules.Error.NotFound));
        room.HoldPublished(read.Id, read.Version);
        entry = read;
        Notice(session, $"Published project {read.Id} ({read.Name} by {read.AuthorName}, version {read.Version}) loaded: {put} cubes. Start runs it.");
        return Code.Ok;
    }

    // A score of 1-5 for the current version of entry id, once, after the character cleared it; never by the author's
    // account. Anywhere.
    public static Code Rate(GameSession session, long id, byte score, out UgdPublished? rated) {
        using GameStorage.Request db = session.GameStorage.Context();
        UgdPublishRules.Error error = db.RateUgdPublished(id, session.AccountId, session.CharacterId, score, WallNow(session), out rated);
        if (error != UgdPublishRules.Error.None) return Refuse(session, From(error));
        Notice(session, $"You rated published project {id} {score}. It has {UgdPublishRules.Counted(rated!.RatingCount, "rating")}, average {rated.Average100 / 100.0:0.00}.");
        return Code.Ok;
    }

    // A report of entry id with a reason (UgdPublishRules.Reason): once an account, never its own. At HideReports
    // reports the entry is hidden (the reporter is not told). Anywhere.
    public static Code Report(GameSession session, long id, byte reason) {
        using GameStorage.Request db = session.GameStorage.Context();
        UgdPublishRules.Error error = db.ReportUgdPublished(id, session.AccountId, session.CharacterId, reason, WallNow(session), out bool hidden);
        if (error != UgdPublishRules.Error.None) return Refuse(session, From(error));
        if (hidden) {
            Logger.Information("Published design lab project {Id} hidden by reports", id);
        }
        Notice(session, $"Published project {id} reported. Thank you.");
        return Code.Ok;
    }

    // The author takes its entry down (not a hidden one). Anywhere.
    public static Code Withdraw(GameSession session, long id) {
        using GameStorage.Request db = session.GameStorage.Context();
        UgdPublishRules.Error error = db.WithdrawUgdPublished(session.AccountId, id);
        if (error != UgdPublishRules.Error.None) return Refuse(session, From(error));
        Notice(session, $"Published project {id} withdrawn.");
        return Code.Ok;
    }

    // A GM hides or unhides entry id from anywhere (the GM check of the GM commands: GameMaster or Admin). An unhide
    // marks its reports reviewed.
    public static Code Hide(GameSession session, long id, bool hide) {
        if (!GmCheck.IsGm(session.Player.Value.Account.AdminPermissions)) return Refuse(session, Code.NotGm);
        using GameStorage.Request db = session.GameStorage.Context();
        UgdPublishRules.Error error = db.HideUgdPublished(id, hide);
        if (error != UgdPublishRules.Error.None) return Refuse(session, From(error));
        Logger.Information("Published design lab project {Id} {Action} by GM character {CharacterId}", id, hide ? "hidden" : "unhidden", session.CharacterId);
        Notice(session, $"Published project {id} {(hide ? "hidden" : "unhidden")}.");
        return Code.Ok;
    }

    private static Code From(UgdPublishRules.Error error) => error switch {
        UgdPublishRules.Error.None => Code.Ok,
        UgdPublishRules.Error.NotFound => Code.NotFound,
        UgdPublishRules.Error.Failed => Code.Failed,
        UgdPublishRules.Error.TooOften => Code.TooOften,
        UgdPublishRules.Error.Description => Code.Description,
        UgdPublishRules.Error.NotCleared => Code.NotCleared,
        UgdPublishRules.Error.AlreadyRated => Code.AlreadyRated,
        UgdPublishRules.Error.Score => Code.Score,
        UgdPublishRules.Error.OwnEntry => Code.OwnEntry,
        UgdPublishRules.Error.AlreadyReported => Code.AlreadyReported,
        UgdPublishRules.Error.Reason => Code.Reason,
        UgdPublishRules.Error.Hidden => Code.Hidden,
        _ => Code.Failed,
    };

    private static UgdPublishRules.Error Of(Code code) => code switch {
        Code.TooOften => UgdPublishRules.Error.TooOften,
        Code.Description => UgdPublishRules.Error.Description,
        Code.NotCleared => UgdPublishRules.Error.NotCleared,
        Code.AlreadyRated => UgdPublishRules.Error.AlreadyRated,
        Code.Score => UgdPublishRules.Error.Score,
        Code.OwnEntry => UgdPublishRules.Error.OwnEntry,
        Code.AlreadyReported => UgdPublishRules.Error.AlreadyReported,
        Code.Reason => UgdPublishRules.Error.Reason,
        _ => UgdPublishRules.Error.Hidden,
    };

    private static Code Refuse(GameSession session, Code code, string text) {
        Notice(session, text);
        return code;
    }

    private static Code Refuse(GameSession session, Code code) {
        Notice(session, Message(code));
        return code;
    }

    private static void Notice(GameSession session, string text) => session.Send(NoticePacket.Message(text));
}
