using System.Diagnostics;
using System.Numerics;
using System.Web;
using Maple2.Lab;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Dungeon;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.PacketLib.Tools;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Server.Core.Packets;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Trigger.Helpers;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Manager.Field.DesignLab;

// One cube cell of the room: x/y on the ground, z up (DesignLabCells).
public readonly record struct LabCell(int X, int Y, int Z);

// The cells of the lab map (62900000): 1 cell = 150 world units, x/y on the ground, z up. The bounds and the map's own
// floor are the room's cube layer's (DesignLabCubes): the box between the xblock's MS2Bounding0/1, the floor layer
// z = 0 at x, y -4..0; the player starts at (0, 0, 1).
public static class DesignLabCells {
    public const float Size = 150f;
    public const int MinX = DesignLabCubes.MinX, MaxX = DesignLabCubes.MaxX, MinY = DesignLabCubes.MinY,
        MaxY = DesignLabCubes.MaxY, MinZ = DesignLabCubes.MinZ, MaxZ = DesignLabCubes.MaxZ;

    public static bool Inside(LabCell cell) => DesignLabCubes.InBounds(cell.X, cell.Y, cell.Z);

    // The map's own floor: no cube goes there and none of it is removed.
    public static bool MapFloor(LabCell cell) => DesignLabCubes.IsStartFloor(cell.X, cell.Y, cell.Z);

    public static Vector3 World(LabCell cell) => new(cell.X * Size, cell.Y * Size, cell.Z * Size);

    // The cell a position stands in: the nearest column, the layer its feet are in (a player on a z = 0 cube is at z 1).
    public static LabCell Of(Vector3 position) => new((int) MathF.Round(position.X / Size), (int) MathF.Round(position.Y / Size),
        (int) MathF.Floor(position.Z / Size + 0.01f));
}

// The script host of one design lab room (our design, not retail): API v1 of the design's script reference. Play builds
// a new state on a clean room, a console line runs in the current one. Everything a script makes is the room's: the
// caps below hold, nothing it spawns rewards (the room is NoRewards), and Play, a stopped script and the room's close
// free all of it. All calls come from the room's field thread, except Close once that thread has ended.
public sealed class DesignLabRoom : IDisposable {
    public const int MaxNpcs = 50, MaxPortals = 20, MaxTimers = 20, MaxBoxes = 30, MaxCubes = DesignLabCubes.Cap;
    public const int SpawnsPerSecond = 10;
    public const int MaxTextChars = 300;
    public const int MaxEvents = 1000;
    // Portal ids of the script's portals: far above any map's own portal id.
    public const int PortalIdBase = 1_900_000_000;
    private const long TextGapMs = 1000;
    // Requests (Run): a Play at most every PlayGapMs, a console line at most every LineGapMs, and after a request that
    // ran t ms the next waits RequestShare * t, so requests take at most a fifth of the field thread.
    public const long PlayGapMs = 2000, LineGapMs = 200;
    private const int RequestShare = 4;
    // Room work the script's calls may ask for (Spend), beside its instruction budget: per event (a Play, a console
    // line, one handler call) and per second (not reset by Play, so a Play loop gets no fresh second).
    public const int HostUnitsPerEvent = 10_000, HostUnitsPerSecond = 20_000;
    // Units per call: a full 4000-cube fill (2 a cell of its box) fits one event, two fit a second.
    public const int CubeUnits = 10, FillCellUnits = 2, ClearCubeUnits = 2, SpawnUnits = 200, PortalUnits = 50,
        BoxUnits = 50, MoveUnits = 20, ToggleUnits = 20, TimerUnits = 20;
    // The map's own floor (DesignLabCells.MapFloor): 5 x 5 cells no cube takes.
    private const int MapFloorCells = 25;
    private const string TimerPrefix = "lab.";

    // The budget cool-down is the owner's across rooms and restarts.
    private static readonly LabCooldowns SharedCooldowns = new(LabBudget.Default);

    private readonly FieldManager field;
    private readonly long ownerId;
    private readonly Func<string, bool> banned;
    private readonly Func<long> clock;
    private readonly LabScript script;

    // The room's cube layer (FieldManager.DesignLabCubes): the script's cubes are placed there as Origin.Script and
    // its packets name the room's own actor.
    public DesignLabCubes Cubes { get; }

    // The wall clock of the clear reward's daily mark (tests replace it).
    public Func<DateTime> WallClock { get; set; } = () => DateTime.Now;
    // What a request's run time is measured with (tests replace it, so a slow machine changes no pace).
    internal TimeProvider RunClock { get; set; } = TimeProvider.System;

    private long nextHandle;
    private long playStart;
    private bool finished;
    // Whether the run is a project's: Start played the saved script, and no console line went in since. Only such a
    // run's clear pays (DesignLabRewardRules).
    private bool projectRun;
    // When each character inside came into the run (room clock): a later comer's run time starts there. A character
    // who goes out is dropped, so coming back starts its time again.
    private readonly Dictionary<long, long> arrived = new();

    private readonly Dictionary<long, FieldNpc> npcs = new();
    private readonly Dictionary<int, long> npcHandles = new();
    private readonly Dictionary<long, LabPortal> portals = new();
    private readonly Dictionary<long, LabBox> boxes = new();
    private readonly Dictionary<string, NamedTimer> timers = new();
    private readonly Dictionary<long, LabCall> calls = new();
    private readonly Dictionary<int, long> playerHandles = new();
    private readonly Queue<long> spawnTimes = new();
    private readonly Queue<(string Event, object? A, object? B)> events = new();
    private readonly Dictionary<string, long> textNext = new();
    private long dropNoteNext;
    // The end of the shown captions' time: the room is in the cinematic key mode until then; 0 when it is not.
    private long captionEnd;
    // The key mode locks the hud, the chat and the keys of every player in the room (the skip keys work for a
    // developer only): it lasts at most MaxCaptionWindowMs from its first caption, however the captions chain, and
    // after it ends no caption starts it again for CaptionCooldownMs, time enough to open the console and stop the
    // script.
    private const long MaxCaptionWindowMs = 30_000;
    private const long CaptionCooldownMs = 10_000;
    private long captionCap;
    private long captionCooldownUntil;
    private long requestNext;
    private long requestNoteNext;
    private long hostWindow = long.MinValue / 2;
    private int hostSecond, hostEvent;
    private List<long> listed = [];

    private sealed record LabPortal(FieldPortal Portal, LabCell? Target, long CloseAt);
    private sealed class LabBox(LabCell min, LabCell max) {
        public readonly LabCell Min = min, Max = max;
        public HashSet<long> Inside = [];
        public bool Contains(LabCell cell) => cell.X >= Min.X && cell.X <= Max.X && cell.Y >= Min.Y && cell.Y <= Max.Y
                                              && cell.Z >= Min.Z && cell.Z <= Max.Z;
    }
    private sealed record NamedTimer(long Due, bool Shown);
    private sealed class LabCall(long due, long period) {
        public long Due = due;
        public readonly long Period = period;
    }

    public DesignLabRoom(FieldManager field, long ownerId, Func<string, bool> banned, Func<long>? clock = null,
                         DesignLabCubes? cubes = null, LabBudget? budget = null, LabCooldowns? cooldowns = null,
                         TimeProvider? scriptClock = null) {
        this.field = field;
        this.ownerId = ownerId;
        this.banned = banned;
        this.clock = clock ?? (() => Environment.TickCount64);
        Cubes = cubes ?? field.DesignLabCubes ?? throw new InvalidOperationException("a design lab room needs its cube layer");
        script = new LabScript(BuildApi(), budget ?? LabBudget.Default, cooldowns ?? SharedCooldowns, ownerId,
            Random.Shared.NextInt64(), SendOwner, scriptClock);
        RebuildNavmesh = layer => field.RebuildNavigation();
    }

    public bool IsRunning => script.IsRunning;
    public bool Finished => finished;
    public int NpcCount => npcs.Values.Count(Alive);
    public int PortalCount => portals.Count;
    public int BoxCount => boxes.Count;
    public int TimerCount => timers.Count + calls.Count;
    // The room work the current or last run took (tests).
    internal int RunUnits => hostEvent;

    // The text of a Ugd 0x1e request. The client sends the file (Play) and a console line (Execute) with the same bytes
    // (OnPlay/OnExecute both write sub 0x1e + the string), so the text tells them apart: a file has more than one
    // line, a console line has one.
    // Requests come from the client, so they are paced (PlayGapMs, LineGapMs, RequestShare); one too soon is refused
    // with a line to the owner (at most one a second).
    public LabResult Run(string text) {
        long now = clock();
        if (TooSoon(now, out LabResult tooFast)) {
            return tooFast;
        }
        bool play = text.Contains('\n');
        long start = RunClock.GetTimestamp();
        LabResult result = play ? Play(text) : Execute(text);
        long ranMs = (long) RunClock.GetElapsedTime(start).TotalMilliseconds;
        requestNext = now + Math.Max(play ? PlayGapMs : LineGapMs, RequestShare * ranMs);
        return result;
    }

    private bool TooSoon(long now, out LabResult refused) {
        refused = default;
        if (now >= requestNext) {
            return false;
        }
        const string tooFast = "[lab] too fast: wait a moment and send it again";
        if (now >= requestNoteNext) {
            requestNoteNext = now + TextGapMs;
            SendOwner(tooFast);
        }
        refused = new LabResult(LabStatus.Error, tooFast);
        return true;
    }

    // The project the room holds: the one loaded or last saved, null before one. Script: the script a save keeps, the
    // last one played (a console line is not kept) or the project's.
    public UgdProject? Project { get; private set; }
    public string Script { get; private set; } = string.Empty;
    // The published entry and version the held project came from (DesignLabProjects.PlayPublished), 0 for an own
    // project. Such a project is not saved from the room, and a clear of its run is recorded for rating.
    public long PublishedId { get; private set; }
    public int PublishedVersion { get; private set; }

    // The navmesh rebuild (the room's navmesh from its cubes): once a Play has run (its script's cubes are in), and on
    // a Start with no script once the project's cubes are in. The field's rebuild by default; none: npcs walk the
    // room's ingested navmesh.
    public Action<DesignLabCubes>? RebuildNavmesh { get; set; }

    // A project comes into the room: the script stops and its things go, every cube gives way to the project's (as the
    // owner's), and its script is the one a save keeps and Start runs. Nothing runs until Start. The cubes put.
    public int Load(UgdProject project) {
        StopScript();
        int put = Cubes.Reset(project.Cubes, field.DesignLabActorId, out _);
        Project = project;
        Script = project.Script;
        PublishedId = 0;
        PublishedVersion = 0;
        return put;
    }

    // The held project (just loaded) is version of published entry id.
    public void HoldPublished(long id, int version) {
        PublishedId = id;
        PublishedVersion = version;
    }

    // A load request: paced as a Play (the project's read and its cubes' reset count), so it is refused before fetch
    // reads the project. false: too soon (the owner was told). project null: not found, the room unchanged.
    public bool TryLoad(Func<UgdProject?> fetch, out UgdProject? project, out int put) {
        project = null;
        put = 0;
        long now = clock();
        if (TooSoon(now, out _)) {
            return false;
        }
        long start = RunClock.GetTimestamp();
        project = fetch();
        if (project != null) {
            put = Load(project);
        }
        long ranMs = (long) RunClock.GetElapsedTime(start).TotalMilliseconds;
        requestNext = now + Math.Max(PlayGapMs, RequestShare * ranMs);
        return true;
    }

    // The project was saved from the room (its hand cubes and Script): the room holds it. null: the held project was
    // deleted; the room keeps its cubes and Script.
    public void Saved(UgdProject? project) {
        Project = project;
        PublishedId = 0;
        PublishedVersion = 0;
        if (project != null) {
            Script = project.Script;
        }
    }

    // Start: the room goes back to the saved project (its cubes and its script; cubes placed since the save go), the
    // navmesh is rebuilt from the cubes, and the script plays. Paced as a Play; refused before a project is held.
    public LabResult Start() {
        if (Project == null) {
            const string none = "[lab] load or save a project first";
            SendOwner(none);
            return new LabResult(LabStatus.Error, none);
        }
        long now = clock();
        if (TooSoon(now, out LabResult tooFast)) {
            return tooFast;
        }
        // A new run: the guests kicked from the last one may come back.
        field.DesignLabGuests?.NewRun();
        long start = RunClock.GetTimestamp();
        StopScript();
        Cubes.Reset(Project.Cubes, field.DesignLabActorId, out _);
        Script = Project.Script;
        LabResult result;
        if (string.IsNullOrWhiteSpace(Script)) {
            RebuildNavmesh?.Invoke(Cubes);
            result = new LabResult(LabStatus.Ok);
        } else {
            result = Play(Script);
        }
        projectRun = !string.IsNullOrWhiteSpace(Script) && script.IsRunning;
        long ranMs = (long) RunClock.GetElapsedTime(start).TotalMilliseconds;
        requestNext = now + Math.Max(PlayGapMs, RequestShare * ranMs);
        return result;
    }

    // Stop: the script ends, and its npcs, portals, timers, boxes and cubes go; the owner's cubes stay.
    public void Stop() {
        StopScript();
    }

    // 1: the owner left; the next Update stops the script (a leave off the field thread).
    private int stopPending;

    // A player leaves the field. The owner (a leave, a disconnect): a running script stops as on Stop, the project's
    // and the owner's cubes stay. Off the field thread (the script is the field thread's), the next Update stops it.
    public void Leave(FieldPlayer player) {
        if (player.Session.CharacterId != ownerId) {
            return;
        }
        if (field.OnFieldThread) {
            StopScript();
        } else {
            Interlocked.Exchange(ref stopPending, 1);
        }
    }

    private void StopScript() {
        Interlocked.Exchange(ref stopPending, 0);
        script.Close();
        ResetRoom();
    }

    public LabResult Play(string source) {
        // A leave before this play no longer stops it.
        Interlocked.Exchange(ref stopPending, 0);
        Script = source;
        ResetRoom();
        playStart = clock();
        projectRun = false;
        ResetArrivals();
        hostEvent = 0;
        LabResult result = Report(script.Play(source));
        // The play's navmesh: the room's cubes now, the ones the script's first run put included. Npcs it spawned walk
        // the old navmesh until the new one is swapped in (FieldManager.RebuildNavigation).
        RebuildNavmesh?.Invoke(Cubes);
        return result;
    }

    // A new run: everyone inside is in it from its start.
    private void ResetArrivals() {
        arrived.Clear();
        foreach (FieldPlayer player in field.Players.Values) {
            arrived[player.Session.CharacterId] = playStart;
        }
    }

    // A console line with no state open starts a run in a fresh one (LabScript.Execute): its now() and finish() time
    // count from here, not from an earlier Play, and so does each player's time in it. A console line changes the
    // run, so it is no longer the project's (it pays nothing).
    public LabResult Execute(string line) {
        if (!script.IsRunning) {
            playStart = clock();
            finished = false;
            ResetArrivals();
        }
        projectRun = false;
        hostEvent = 0;
        return Report(script.Execute(line));
    }

    // One room tick: portals that close, then the due timers, the boxes' enter/leave and the queued deaths go to the
    // script's handlers, which share one tick budget.
    public void Update() {
        if (Interlocked.Exchange(ref stopPending, 0) != 0) {
            StopScript();
            return;
        }
        long now = clock();
        ClosePortals(now);
        PruneNpcs();
        if (captionEnd > 0 && now >= captionEnd) {
            EndCaptions();
        }
        TrackArrivals(now);
        if (!script.IsRunning || finished) {
            events.Clear();
            return;
        }

        foreach ((string name, NamedTimer timer) in timers.Where(entry => entry.Value.Due <= now).ToList()) {
            timers.Remove(name);
            field.Timers?.Remove(TimerPrefix + name);
            Enqueue("timer", name, null);
        }
        foreach ((long id, LabCall call) in calls.Where(entry => entry.Value.Due <= now).OrderBy(entry => entry.Value.Due).ToList()) {
            if (call.Period <= 0) {
                calls.Remove(id);
                Enqueue("__call", id, true);
            } else {
                call.Due = Math.Max(call.Due + call.Period, now + 1);
                Enqueue("__call", id, false);
            }
        }
        foreach ((long handle, LabBox box) in boxes) {
            var inside = new HashSet<long>();
            foreach (FieldPlayer player in field.Players.Values) {
                if (box.Contains(DesignLabCells.Of(player.Position))) {
                    inside.Add(PlayerHandle(player));
                }
            }
            foreach (long player in inside.Where(player => !box.Inside.Contains(player)).Order()) {
                Enqueue("enter", handle, player);
            }
            foreach (long player in box.Inside.Where(player => !inside.Contains(player)).Order()) {
                Enqueue("leave", handle, player);
            }
            box.Inside = inside;
        }

        if (events.Count == 0) {
            return;
        }
        script.BeginTick();
        for (int count = events.Count; count > 0 && events.Count > 0; count--) {
            if (finished || !script.IsRunning) {
                break;
            }
            (string ev, object? a, object? b) = events.Peek();
            hostEvent = 0;
            LabResult result = script.CallEvent(ev, a, b);
            if (result.Status == LabStatus.TickFull) {
                // The tick's time went on room work or a stall: the rest wait for the next tick.
                break;
            }
            if (!finished) {
                // finish clears the queue from inside the call.
                events.TryDequeue(out _);
            }
            Report(result);
        }
    }

    // A death in the room (FieldNpc.OnDeath): npc_dead for a script's npc.
    public void NpcDied(FieldNpc npc) {
        if (npcHandles.TryGetValue(npc.ObjectId, out long handle) && script.IsRunning && !finished) {
            Enqueue("npc_dead", handle, null);
        }
    }

    // A player's death in the room (FieldPlayer.OnDeath).
    public void PlayerDied(FieldPlayer player) {
        if (script.IsRunning && !finished) {
            Enqueue("player_dead", PlayerHandle(player), null);
        }
    }

    // Moves the player to the cell when the map's floor or a cube is directly below it (a cube built while the script
    // runs counts at once); false: the player stays. The cell itself is checked, not the field's navmesh, whose search
    // reaches a cell past an edge and two cells up.
    // The cell itself must be free of a cube: the player (1.4 m, the navmesh's agent height, in a 1.5 m cell) fills one cell.
    private bool MoveTo(FieldPlayer player, LabCell cell) {
        var below = cell with { Z = cell.Z - 1 };
        if (!DesignLabCells.MapFloor(below) && Cubes.HandleAt(below.X, below.Y, below.Z) == null) {
            return false;
        }
        if (Cubes.HandleAt(cell.X, cell.Y, cell.Z) != null) {
            return false;
        }
        player.PlaceAt(DesignLabCells.World(cell), player.Rotation);
        return true;
    }

    // A use of one of the script's portals: "exit" leaves the lab, a cell target moves the player there. false: not
    // a script portal.
    public bool UsePortal(GameSession session, FieldPortal fieldPortal) {
        LabPortal? portal = portals.Values.FirstOrDefault(entry => entry.Portal.ObjectId == fieldPortal.ObjectId);
        if (portal == null) {
            return false;
        }
        if (portal.Target is { } target) {
            // A target cell with no floor under it (nothing built there): the player stays and is told.
            if (!MoveTo(session.Player, target)) {
                session.Send(NoticePacket.Message("This portal leads nowhere: there is no floor at its target."));
            }
        } else {
            session.LeaveDesignLab();
        }
        return true;
    }

    // The room closes: the script stops and everything it made goes, but its cubes: the field's cube layer closes
    // with the field. From the field thread, or from the disposing thread after the field's thread was joined
    // (FieldManager.Dispose): the script is then closed from that thread.
    public void Close() {
        ResetRoom(clearCubes: false);
        script.CloseAfterOwnerEnded();
    }

    public void Dispose() => Close();

    private void Enqueue(string ev, object? a, object? b) {
        if (events.Count < MaxEvents) {
            events.Enqueue((ev, a, b));
        }
    }

    // Errors and stops go to the owner as chat lines; a stopped script leaves nothing behind.
    private LabResult Report(LabResult result) {
        switch (result.Status) {
            case LabStatus.Error:
            case LabStatus.CoolingDown:
                SendOwner(result.Message ?? "[lab] error");
                break;
            case LabStatus.Stopped:
                SendOwner(result.Message ?? "[lab] script stopped");
                ResetRoom();
                break;
        }
        return result;
    }

    // Script text (log, error): a notice's text is HTML-encoded by its packet (InterfaceText). log() joins its values
    // with tabs, as Lua's print does; the chat line draws a tab with no width, so each tab goes out as four spaces.
    private void SendOwner(string text) {
        FieldPlayer? owner = Owner();
        owner?.Session.Send(NoticePacket.Message(text.Replace("\t", "    ")));
    }

    private FieldPlayer? Owner() => field.Players.Values.FirstOrDefault(player => player.Session.CharacterId == ownerId);

    private long PlayerHandle(FieldPlayer player) {
        if (!playerHandles.TryGetValue(player.ObjectId, out long handle)) {
            handle = ++nextHandle;
            playerHandles[player.ObjectId] = handle;
        }
        return handle;
    }

    private FieldPlayer? PlayerOf(long handle) {
        foreach (FieldPlayer player in field.Players.Values) {
            if (playerHandles.TryGetValue(player.ObjectId, out long known) && known == handle) {
                return player;
            }
        }
        return null;
    }

    private bool Alive(FieldNpc npc) => !npc.IsDead && (field.Mobs.ContainsKey(npc.ObjectId) || field.Npcs.ContainsKey(npc.ObjectId));

    // Handles of npcs the field removed (a corpse gone) are dead.
    private void PruneNpcs() {
        foreach ((long handle, FieldNpc npc) in npcs.Where(entry => !field.Mobs.ContainsKey(entry.Value.ObjectId)
                                                                    && !field.Npcs.ContainsKey(entry.Value.ObjectId)).ToList()) {
            npcs.Remove(handle);
            npcHandles.Remove(npc.ObjectId);
        }
    }

    private void ClosePortals(long now) {
        foreach ((long handle, LabPortal portal) in portals.Where(entry => entry.Value.CloseAt > 0 && entry.Value.CloseAt <= now).ToList()) {
            portals.Remove(handle);
            field.RemovePortal(portal.Portal.ObjectId);
        }
    }

    // Play, a stop and the close: the script's npcs, portals, timers, boxes and (but on the close) its cubes go; the
    // owner's own cubes stay. The spawn and room-work seconds go on, so a Play does not start a fresh second.
    private void ResetRoom(bool clearCubes = true) {
        foreach (FieldNpc npc in npcs.Values) {
            field.RemoveNpc(npc.ObjectId);
        }
        npcs.Clear();
        npcHandles.Clear();
        foreach (LabPortal portal in portals.Values) {
            field.RemovePortal(portal.Portal.ObjectId);
        }
        portals.Clear();
        HideTimers();
        EndCaptions();
        calls.Clear();
        boxes.Clear();
        events.Clear();
        textNext.Clear();
        listed = [];
        if (clearCubes) {
            Cubes.Clear(field.DesignLabActorId, scriptOnly: true);
        }
        finished = false;
    }

    // The captions' time is over (or the room resets): the key mode goes off, which takes the caption pane with it.
    private void EndCaptions(bool cooldown = true) {
        if (captionEnd == 0) {
            return;
        }
        captionEnd = 0;
        captionCap = 0;
        if (cooldown) {
            captionCooldownUntil = clock() + CaptionCooldownMs;
        }
        field.Broadcast(CinematicPacket.ToggleUi(false));
    }

    // The last player left the room: the field stops ticking (FieldManager.Update), so the key mode ends now, not
    // with a stale end and cap the next caption would run under. No one is held in it: no cooldown.
    public void PlayerLeft() {
        if (field.Players.IsEmpty) {
            EndCaptions(cooldown: false);
        }
    }

    // A shown countdown is ended by a zero-length one in its place.
    private void HideTimers() {
        foreach ((string name, NamedTimer timer) in timers) {
            field.Timers?.Remove(TimerPrefix + name);
            if (timer.Shown) {
                field.Broadcast(TriggerPacket.TimerDialog(new TickTimer(0, true, 0, true)));
            }
        }
        timers.Clear();
    }

    #region arguments
    private static object? Arg(IReadOnlyList<object?> args, int index) => index < args.Count ? args[index] : null;

    private static int Int(IReadOnlyList<object?> args, int index, string fn, string what) {
        return Arg(args, index) switch {
            long value and >= int.MinValue and <= int.MaxValue => (int) value,
            double value when double.IsFinite(value) && value == Math.Floor(value) && Math.Abs(value) <= int.MaxValue => (int) value,
            _ => throw new LabScriptException($"{fn}: {what} must be a whole number"),
        };
    }

    private static int? OptInt(IReadOnlyList<object?> args, int index, string fn, string what) =>
        Arg(args, index) == null ? null : Int(args, index, fn, what);

    private static double Num(IReadOnlyList<object?> args, int index, string fn, string what) {
        return Arg(args, index) switch {
            long value => value,
            double value when double.IsFinite(value) => value,
            _ => throw new LabScriptException($"{fn}: {what} must be a number"),
        };
    }

    private static double? OptNum(IReadOnlyList<object?> args, int index, string fn, string what) =>
        Arg(args, index) == null ? null : Num(args, index, fn, what);

    // A handle argument: nil is a dead handle (null), anything but a whole number is an error.
    private static long? Handle(IReadOnlyList<object?> args, int index, string fn) {
        return Arg(args, index) switch {
            null => null,
            long value => value,
            double value when value == Math.Floor(value) && double.IsFinite(value) => (long) value,
            _ => throw new LabScriptException($"{fn}: a handle must be a whole number"),
        };
    }

    private static LabCell Cell(IReadOnlyList<object?> args, int index, string fn) {
        var cell = new LabCell(Int(args, index, fn, "x"), Int(args, index + 1, fn, "y"), Int(args, index + 2, fn, "z"));
        if (!DesignLabCells.Inside(cell)) {
            throw new LabScriptException($"{fn}: cell ({cell.X}, {cell.Y}, {cell.Z}) is outside the room " +
                                         $"(x {DesignLabCells.MinX}..{DesignLabCells.MaxX}, y {DesignLabCells.MinY}..{DesignLabCells.MaxY}, " +
                                         $"z {DesignLabCells.MinZ}..{DesignLabCells.MaxZ})");
        }
        return cell;
    }

    private static (LabCell Min, LabCell Max) Box(IReadOnlyList<object?> args, int index, string fn) {
        LabCell a = Cell(args, index, fn);
        LabCell b = Cell(args, index + 3, fn);
        return (new LabCell(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Min(a.Z, b.Z)),
            new LabCell(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), Math.Max(a.Z, b.Z)));
    }

    // The layer's rotation: a quarter turn (-90 and 360 wrap), refused before any work.
    private static float CubeRotation(IReadOnlyList<object?> args, int index, string fn) {
        double rotation = OptNum(args, index, fn, "rotation") ?? 0;
        if (DesignLabCubes.CubeRotation((float) rotation) is not float turn) {
            throw CubeError(fn, DesignLabCubes.Result.BadRotation);
        }
        return turn;
    }

    // A refused cube call: the layer's own message.
    private static LabScriptException CubeError(string fn, DesignLabCubes.Result result) => new($"{fn}: {DesignLabCubes.Message(result)}");

    // Shown text: a string of at most MaxTextChars without a banned word. A banner (plain = true) is shown by the
    // client's banner panel as plain text and copied to the chat as markup (a type 6 banner's chat line), so it goes out
    // as typed but may not hold a tag's brackets.
    private string Text(IReadOnlyList<object?> args, int index, string fn, string what, bool plain = false) {
        if (Arg(args, index) is not string text) {
            throw new LabScriptException($"{fn}: {what} must be a string");
        }
        if (text.Length > MaxTextChars) {
            throw new LabScriptException($"{fn}: {what} is longer than {MaxTextChars} characters");
        }
        if (banned(text)) {
            throw new LabScriptException($"{fn}: {what} holds a banned word");
        }
        if (plain) {
            if (text.AsSpan().IndexOfAny('<', '>') >= 0) {
                throw new LabScriptException($"{fn}: {what} may not hold < or >");
            }
            return text;
        }
        // The client shows balloon, caption and notice text as markup; those packets (but the notice) write it as
        // given, so a script's text is encoded here and shown as typed, never as tags.
        return HttpUtility.HtmlEncode(text);
    }

    private static int Seconds(IReadOnlyList<object?> args, int index, string fn, double fallback, double max) {
        double seconds = OptNum(args, index, fn, "seconds") ?? fallback;
        if (seconds <= 0 || seconds > max) {
            throw new LabScriptException($"{fn}: seconds must be above 0 and at most {max}");
        }
        return (int) Math.Round(seconds * 1000);
    }

    // One shown line a second for each kind; a line over the rate is dropped and the owner told (once a second).
    private bool TextAllowed(string fn) {
        long now = clock();
        if (textNext.TryGetValue(fn, out long next) && now < next) {
            if (now >= dropNoteNext) {
                dropNoteNext = now + TextGapMs;
                SendOwner($"[lab] {fn}: one line a second, a line was dropped");
            }
            return false;
        }
        textNext[fn] = now + TextGapMs;
        return true;
    }
    #endregion

    private LabApi BuildApi() {
        var api = new LabApi { Prelude = LabPrelude.Source };
        void Add(string name, Func<IReadOnlyList<object?>, object?> function) => api.RegisterHidden(name, args => function(args));

        // Build
        // The room's cube layer checks the item, the cell, the floor and the cap; a refusal is a script error with
        // its message. The units are drawn first (a refused call is still room work).
        Add("cube", args => {
            int item = Int(args, 0, "cube", "item");
            LabCell cell = Cell(args, 1, "cube");
            float rotation = CubeRotation(args, 4, "cube");
            Spend(CubeUnits, "cube");
            DesignLabCubes.Result result = Cubes.Place(item, cell.X, cell.Y, cell.Z, rotation, field.DesignLabActorId,
                out PlotCube? cube, origin: DesignLabCubes.Origin.Script);
            if (result != DesignLabCubes.Result.Placed || cube == null) {
                throw CubeError("cube", result);
            }
            return cube.Id;
        });
        Add("fill", args => {
            int item = Int(args, 0, "fill", "item");
            (LabCell min, LabCell max) = Box(args, 1, "fill");
            float rotation = CubeRotation(args, 7, "fill");
            // Past the cap whatever is placed: refused before any work, so the layer scans at most Cap + 25 cells.
            long volume = (long) (max.X - min.X + 1) * (max.Y - min.Y + 1) * (max.Z - min.Z + 1);
            if (volume > MaxCubes + MapFloorCells) {
                throw CubeError("fill", DesignLabCubes.Result.Cap);
            }
            Spend(FillCellUnits * volume, "fill");
            DesignLabCubes.Result result = Cubes.Fill(item, min.X, min.Y, min.Z, max.X, max.Y, max.Z, rotation, out int placed,
                DesignLabCubes.Origin.Script);
            if (result != DesignLabCubes.Result.Placed) {
                throw CubeError("fill", result);
            }
            return (long) placed;
        });
        // A script removes only the cubes scripts placed: a hand-built cube answers nil, as an empty cell does.
        Add("uncube", args => {
            long? handle = Handle(args, 0, "uncube");
            Spend(CubeUnits, "uncube");
            return handle is long known && Cubes.Remove(known, field.DesignLabActorId, scriptOnly: true) ? true : null;
        });
        Add("uncube_at", args => {
            LabCell cell = Cell(args, 0, "uncube_at");
            Spend(CubeUnits, "uncube_at");
            DesignLabCubes.Result result = Cubes.RemoveAt(cell.X, cell.Y, cell.Z, field.DesignLabActorId, scriptOnly: true);
            return result switch {
                DesignLabCubes.Result.Removed => true,
                DesignLabCubes.Result.Empty or DesignLabCubes.Result.HandCube or DesignLabCubes.Result.StartFloor => null,
                _ => throw CubeError("uncube_at", result),
            };
        });
        Add("uncube_all", _ => {
            Spend(ClearCubeUnits * (long) Cubes.ScriptCount, "uncube_all");
            return (long) Cubes.Clear(field.DesignLabActorId, scriptOnly: true);
        });
        Add("cube_at", args => {
            LabCell cell = Cell(args, 0, "cube_at");
            return Cubes.HandleAt(cell.X, cell.Y, cell.Z);
        });

        // Npcs
        Add("spawn", args => (object?) Spawn(args));
        Add("despawn", args => {
            if (Handle(args, 0, "despawn") is not long handle || !npcs.Remove(handle, out FieldNpc? npc)) {
                return null;
            }
            npcHandles.Remove(npc.ObjectId);
            field.RemoveNpc(npc.ObjectId);
            return true;
        });
        Add("alive", args => Handle(args, 0, "alive") is long handle && npcs.TryGetValue(handle, out FieldNpc? npc) && Alive(npc));
        Add("hp", args => LiveNpc(args, "hp") is { } npc ? npc.Stats.Values[BasicAttribute.Health].Current : null);
        Add("hpmax", args => LiveNpc(args, "hp") is { } npc ? npc.Stats.Values[BasicAttribute.Health].Total : null);
        Add("talk", args => {
            FieldNpc? npc = LiveNpc(args, "talk");
            string text = Text(args, 1, "talk", "text");
            int duration = Seconds(args, 2, "talk", 3, 30);
            if (npc == null || !TextAllowed("talk")) {
                return null;
            }
            field.Broadcast(CinematicPacket.BalloonTalk(CinematicPacket.BalloonText.Trigger, npc.ObjectId, text, duration, 0));
            return true;
        });
        Add("npcs_count", _ => {
            listed = npcs.Where(entry => Alive(entry.Value)).Select(entry => entry.Key).Order().ToList();
            return (long) listed.Count;
        });
        Add("npcs_at", args => Listed(args));

        // Portals
        Add("portal", args => {
            LabCell cell = Cell(args, 0, "portal");
            LabCell? target = Arg(args, 3) switch {
                "exit" => null,
                "to" => Cell(args, 4, "portal"),
                _ => throw new LabScriptException("portal: target must be \"exit\" or {x, y, z}"),
            };
            int? open = Arg(args, 7) == null ? null : Seconds(args, 7, "portal", 0, 3600);
            if (portals.Count >= MaxPortals) {
                throw new LabScriptException($"portal: at most {MaxPortals} portals");
            }
            Spend(PortalUnits, "portal");
            long handle = ++nextHandle;
            Vector3 position = DesignLabCells.World(cell);
            // The client makes a portal entity for a sent portal only of a spawned type (3, 4, 5, 6, 7, 10, 11, 16) and
            // draws it from the sent model (RegisterPortal, worldservice_1.cpp:9024-9112); a type 0 portal is bound only
            // to the map's own placed portal of its id, which the lab has none of, so it was neither shown nor usable.
            // The lab's portal is the event portal (type 3 and its model, as SpawnEventPortal).
            var metadata = new Portal(PortalIdBase + FreePortalSlot(), 0, 0, PortalType.Event, PortalActionType.Interact, position, Vector3.Zero,
                new Vector3(DesignLabCells.Size, DesignLabCells.Size, DesignLabCells.Size), 0, 0, true, false, true);
            FieldPortal fieldPortal = field.SpawnPortal(metadata, position, Vector3.Zero);
            fieldPortal.Model = "Eff_Com_Portal_E";
            field.Broadcast(PortalPacket.Add(fieldPortal));
            portals[handle] = new LabPortal(fieldPortal, target, open is int ms ? clock() + ms : 0);
            return handle;
        });
        Add("portal_on", args => {
            if (Handle(args, 0, "portal_on") is not long handle || !portals.TryGetValue(handle, out LabPortal? portal)) {
                return null;
            }
            if (Arg(args, 1) is not bool on) {
                throw new LabScriptException("portal_on: on must be true or false");
            }
            Spend(ToggleUnits, "portal_on");
            portal.Portal.Visible = on;
            portal.Portal.Enabled = on;
            field.Broadcast(PortalPacket.Update(portal.Portal));
            return true;
        });

        // Areas
        Add("box", args => {
            (LabCell min, LabCell max) = Box(args, 0, "box");
            if (boxes.Count >= MaxBoxes) {
                throw new LabScriptException($"box: at most {MaxBoxes} boxes");
            }
            Spend(BoxUnits, "box");
            long handle = ++nextHandle;
            boxes[handle] = new LabBox(min, max);
            return handle;
        });
        Add("players_in", args => {
            if (Handle(args, 0, "players_in") is not long handle || !boxes.TryGetValue(handle, out LabBox? box)) {
                return null;
            }
            return (long) field.Players.Values.Count(player => box.Contains(DesignLabCells.Of(player.Position)));
        });

        // Players
        Add("players_count", _ => {
            listed = field.Players.Values.Select(PlayerHandle).Order().ToList();
            return (long) listed.Count;
        });
        Add("players_at", args => Listed(args));
        Add("owner", _ => Owner() is { } owner ? PlayerHandle(owner) : null);
        Add("move", args => {
            long? handle = Handle(args, 0, "move");
            LabCell cell = Cell(args, 1, "move");
            if (handle is not long known || PlayerOf(known) is not { } player) {
                return null;
            }
            Spend(MoveUnits, "move");
            // false: no floor directly under the cell, the player stays.
            return MoveTo(player, cell);
        });

        // Text
        Add("say", args => {
            string text = Text(args, 0, "say", "text");
            if (!TextAllowed("say")) {
                return false;
            }
            field.Broadcast(NoticePacket.Message(text, htmlEncoded: true));
            return true;
        });
        Add("banner", args => {
            string text = Text(args, 0, "banner", "text", plain: true);
            int duration = Seconds(args, 1, "banner", 3, 30);
            if (!TextAllowed("banner")) {
                return false;
            }
            field.Broadcast(MassiveEventPacket.Banner(BannerType.Text, text, duration));
            return true;
        });
        Add("caption", args => {
            string title = Text(args, 0, "caption", "title");
            string description = Text(args, 1, "caption", "text");
            int duration = Seconds(args, 2, "caption", 3, 30);
            if (!TextAllowed("caption")) {
                return false;
            }
            // The client shows a caption only in the cinematic sub scene: its pane (UICutSceneCinematic) is shown as the sub
            // scene is entered and hidden as it is left (uiservice.cpp:843-846, 902-904), and OnPacketSetCaption returns
            // without its movie (uicutscenecinematic.cpp:727-730). So the room enters the key mode for the caption's time,
            // as a trigger does around show_caption with set_cinematic_ui, and leaves it when the last caption is over.
            // A caption is cut at the mode's cap and refused during the cooldown after it (false). The key mode goes
            // out with every caption: entering the sub scene a client is in already does nothing (gfxsceneservice.cpp:
            // 127-128), and a player who came in since enters it.
            long now = clock();
            if (captionEnd == 0 && now < captionCooldownUntil) {
                return false;
            }
            long cap = captionEnd == 0 ? now + MaxCaptionWindowMs : captionCap;
            long end = Math.Min(cap, now + duration);
            if (end <= now) {
                return false;
            }
            captionCap = cap;
            captionEnd = Math.Max(captionEnd, end);
            field.Broadcast(CinematicPacket.ToggleUi(true));
            field.Broadcast(CinematicPacket.Caption("VerticalCaption", title, description, Align.center, 0, 0, (int) (end - now), 1f));
            return true;
        });

        // Time
        Add("timer", args => {
            if (Arg(args, 0) is not string { Length: > 0 and <= 32 } name) {
                throw new LabScriptException("timer: name must be a string of 1 to 32 characters");
            }
            int duration = Seconds(args, 1, "timer", 0, 3600);
            bool show = Arg(args, 2) switch {
                null => false,
                bool value => value,
                _ => throw new LabScriptException("timer: show must be true or false"),
            };
            if (!timers.ContainsKey(name) && TimerCount >= MaxTimers) {
                throw new LabScriptException($"timer: at most {MaxTimers} timers");
            }
            if (show) {
                Spend(TimerUnits, "timer");
            }
            timers[name] = new NamedTimer(clock() + duration, show);
            if (show) {
                var tick = new TickTimer(duration, true, 0, true);
                if (field.Timers != null) {
                    field.Timers[TimerPrefix + name] = tick;
                }
                field.Broadcast(TriggerPacket.TimerDialog(tick));
            }
            return true;
        });
        Add("after", args => {
            double seconds = Num(args, 0, "after", "seconds");
            bool every = Arg(args, 1) is true;
            string fn = every ? "every" : "after";
            if (seconds < 0.1 || seconds > 86400) {
                throw new LabScriptException($"{fn}: seconds must be from 0.1 to 86400");
            }
            if (TimerCount >= MaxTimers) {
                throw new LabScriptException($"{fn}: at most {MaxTimers} timers");
            }
            long ms = (long) Math.Round(seconds * 1000);
            long handle = ++nextHandle;
            calls[handle] = new LabCall(clock() + ms, every ? ms : 0);
            return handle;
        });
        Add("cancel", args => Handle(args, 0, "cancel") is long handle && calls.Remove(handle) ? true : null);
        Add("now", _ => (clock() - playStart) / 1000.0);

        // End
        Add("finish", args => {
            DungeonState state = Arg(args, 0) switch {
                "clear" => DungeonState.Clear,
                "fail" => DungeonState.Fail,
                _ => throw new LabScriptException("finish: result must be \"clear\" or \"fail\""),
            };
            string? text = Arg(args, 1) == null ? null : Text(args, 1, "finish", "text", plain: true);
            if (finished) {
                throw new LabScriptException("finish: the run is already finished");
            }
            finished = true;
            HideTimers();
            EndCaptions(); // the finish banner and the results are not shown in the key mode
            calls.Clear();
            events.Clear();
            Finish(state);
            if (text != null) {
                field.Broadcast(MassiveEventPacket.Banner(BannerType.Text, text, 5000));
            }
            return null;
        });

        return api;
    }

    private void TrackArrivals(long now) {
        foreach (FieldPlayer player in field.Players.Values) {
            arrived.TryAdd(player.Session.CharacterId, now);
        }
        if (arrived.Count > field.Players.Count) {
            var inside = field.Players.Values.Select(player => player.Session.CharacterId).ToHashSet();
            foreach (long characterId in arrived.Keys.Where(id => !inside.Contains(id)).ToList()) {
                arrived.Remove(characterId);
            }
        }
    }

    // The run's end for everyone inside, through the client's dungeon end: the closing photo (RoomDungeon 10,
    // UIDungeonClosingPhotoDialog::OnClosingPhotoPacket, uidungeonclosingphotodialog.cpp:377) names who was in the
    // run, a value 0 entry showing no record line; then each player's result window (DungeonReward 0,
    // UIDungeonRewardDialog::OnRewardPacket, uidungeonrewarddialog.cpp:557) with the clear, the run time and the clear
    // reward's meso and exp lines when it is paid. The lab pays nothing else (DesignLabRules.NoRewards).
    private void Finish(DungeonState state) {
        long end = clock();
        List<FieldPlayer> players = field.Players.Values.OrderBy(player => player.ObjectId).ToList();
        field.Broadcast(DungeonRoomPacket.DungeonResult(state, players.ToDictionary(player => player.Session.CharacterId,
            player => new DungeonUserResult(player.Session.CharacterId, DungeonAccumulationRecordType.TotalDamage, 0))));

        bool cleared = state == DungeonState.Clear;
        TimeSpan runTime = TimeSpan.FromMilliseconds(Math.Max(0, end - playStart));
        string names = string.Join(", ", players.Select(player => player.Value.Character.Name));
        field.Broadcast(NoticePacket.Message(cleared
            ? $"Design lab run cleared in {RunText(runTime)} by {names}."
            : $"Design lab run failed after {RunText(runTime)}."));

        DateTime wallNow = WallClock();
        long nowSeconds = wallNow.ToEpochSeconds();
        long markEnd = DesignLabRewardRules.MarkEnd(wallNow).ToEpochSeconds();
        foreach (FieldPlayer player in players) {
            GameSession session = player.Session;
            TimeSpan run = DesignLabRewardRules.RunTime(playStart, arrived.GetValueOrDefault(session.CharacterId, end), end);
            DesignLabRewardRules.Refusal refusal = DesignLabRewardRules.Check(cleared, projectRun, Project?.AccountId ?? 0,
                session.AccountId, run, paidToday: false);
            // The day's mark is read (and so made) only for a run that pays otherwise.
            GameEventUserValue? mark = refusal == DesignLabRewardRules.Refusal.None
                ? session.GameEvent.Get(DesignLabRewardRules.DailyMark, DesignLabRewardRules.DailyMarkEventId, markEnd, nowSeconds)
                : null;
            if (mark != null && mark.Long() > 0) {
                refusal = DesignLabRewardRules.Refusal.AlreadyToday;
            }
            var pay = new StoredPay(session);
            Action? tellMeso = null, tellExp = null;
            if (mark != null && refusal == DesignLabRewardRules.Refusal.None) {
                // The mark and the pay are one store: a mark that is not saved pays nothing, and a saved one has paid.
                tellMeso = pay.Mesos(DesignLabRewardRules.Meso);
                // The fixed amount as it is: no rest exp spent, no prestige row, no level factor.
                tellExp = pay.FixedExp(DesignLabRewardRules.Exp);
                var marks = EventClaim.Marks(session, [new EventClaim.Mark(DesignLabRewardRules.DailyMarkEventId, DesignLabRewardRules.DailyMark, nowSeconds.ToString())]);
                if (marks is not var (saveMark, setMark) || !session.TrySavePurchase(db => {
                        db.AfterCommit(setMark);
                        return saveMark(db) && pay.Write(db);
                    }, undo: pay.TakeBack)) {
                    refusal = DesignLabRewardRules.Refusal.NotStored;
                }
            }

            var record = new DungeonUserRecord(0, session.CharacterId) {
                IsDungeonSuccess = cleared,
                WithParty = players.Count > 1,
                TotalSeconds = (int) Math.Min(run.TotalSeconds, int.MaxValue),
            };
            if (refusal == DesignLabRewardRules.Refusal.None) {
                tellMeso?.Invoke();
                tellExp?.Invoke();
                record.Rewards[DungeonRewardType.Meso] = (int) DesignLabRewardRules.Meso;
                record.Rewards[DungeonRewardType.Exp] = (int) DesignLabRewardRules.Exp;
            }
            session.Send(DungeonRewardPacket.Dungeon(record));
            if (refusal != DesignLabRewardRules.Refusal.None && cleared) {
                session.Send(NoticePacket.Message(DesignLabRewardRules.Message(refusal)));
            }
            // A published version's clear: another account's character may rate that version now (RecordUgdClear
            // refuses the author's own account).
            if (cleared && projectRun && PublishedId != 0) {
                bool recorded;
                using (GameStorage.Request db = session.GameStorage.Context()) {
                    recorded = db.RecordUgdClear(PublishedId, PublishedVersion, session.CharacterId, session.AccountId, wallNow.ToUniversalTime());
                }
                if (recorded) {
                    session.Send(NoticePacket.Message($"Rate published project {PublishedId} (1-5): /designlab rate {PublishedId} <score>."));
                }
            }
        }
    }

    private static string RunText(TimeSpan run) => $"{(int) run.TotalMinutes}:{run.Seconds:00}";

    // The lowest portal id slot (1..MaxPortals) no live script portal has: ids stay in PortalIdBase + 1..20.
    private int FreePortalSlot() {
        for (int slot = 1; ; slot++) {
            if (portals.Values.All(portal => portal.Portal.Value.Id != PortalIdBase + slot)) {
                return slot;
            }
        }
    }

    private object? Listed(IReadOnlyList<object?> args) {
        int index = Int(args, 0, "list", "index");
        return index >= 1 && index <= listed.Count ? listed[index - 1] : null;
    }

    private FieldNpc? LiveNpc(IReadOnlyList<object?> args, string fn) =>
        Handle(args, 0, fn) is long handle && npcs.TryGetValue(handle, out FieldNpc? npc) && Alive(npc) ? npc : null;

    // Monsters of the normal field pool only: an npc a region spawn can pick (it has a main or sub spawn tag; "None"
    // marks none, as on field bosses), no field, event or dungeon boss (class 4 and up), no friendly (quest, event)
    // npc, no shop, none the played client lacks. Puzzle and other gimmick npcs have no spawn tag.
    public static bool Allowed(NpcMetadata npc) =>
        npc.Basic.Friendly == 0 && npc.Basic.ShopId == 0 && !npc.Basic.NotInPlayedClient && npc.Basic.Class <= MaxNpcClass
        && npc.Basic.MainTags.Concat(npc.Basic.SubTags).Any(tag => tag.Length > 0 && tag != "None");

    // Class 3 is an elite; 4 a field or event boss, 6 and 7 dungeon bosses.
    private const int MaxNpcClass = 3;

    private long Spawn(IReadOnlyList<object?> args) {
        int id = Int(args, 0, "spawn", "npc");
        LabCell cell = Cell(args, 1, "spawn");
        double rotation = OptNum(args, 4, "spawn", "rotation") ?? 0;
        if (field.NpcMetadata == null || !field.NpcMetadata.TryGet(id, out NpcMetadata? metadata)) {
            throw new LabScriptException($"spawn: no npc {id}");
        }
        if (!Allowed(metadata)) {
            throw new LabScriptException($"spawn: npc {id} is not allowed (only monsters of the normal field pool, no bosses)");
        }
        if (NpcCount >= MaxNpcs) {
            throw new LabScriptException($"spawn: at most {MaxNpcs} npcs alive");
        }
        long now = clock();
        while (spawnTimes.Count > 0 && spawnTimes.Peek() <= now - 1000) {
            spawnTimes.Dequeue();
        }
        if (spawnTimes.Count >= SpawnsPerSecond) {
            throw new LabScriptException($"spawn: at most {SpawnsPerSecond} spawns a second");
        }
        Spend(SpawnUnits, "spawn");
        FieldNpc? npc = field.SpawnNpc(metadata, DesignLabCells.World(cell), new Vector3(0, 0, (float) rotation));
        if (npc == null) {
            throw new LabScriptException($"spawn: npc {id} could not be placed at ({cell.X}, {cell.Y}, {cell.Z})");
        }
        spawnTimes.Enqueue(now);
        field.Broadcast(FieldPacket.AddNpc(npc));
        field.Broadcast(ProxyObjectPacket.AddNpc(npc));
        npc.Update(now);
        long handle = ++nextHandle;
        npcs[handle] = npc;
        npcHandles[npc.ObjectId] = handle;
        return handle;
    }

    // Room work a call asks for, taken before the work: over the event's or the second's allowance the call is a
    // script error (a pcall may catch it; the check is O(1), so a pcall loop is held by the instruction budget).
    private void Spend(long units, string function) {
        long now = clock();
        if (now - hostWindow >= 1000) {
            hostWindow = now;
            hostSecond = 0;
        }
        if (hostEvent + units > HostUnitsPerEvent) {
            throw new LabScriptException($"{function}: too much room work in one run ({units} asked, {HostUnitsPerEvent - hostEvent} of {HostUnitsPerEvent} left)");
        }
        if (hostSecond + units > HostUnitsPerSecond) {
            throw new LabScriptException($"{function}: too much room work this second ({units} asked, {HostUnitsPerSecond - hostSecond} of {HostUnitsPerSecond} left)");
        }
        hostEvent += (int) units;
        hostSecond += (int) units;
    }
}
