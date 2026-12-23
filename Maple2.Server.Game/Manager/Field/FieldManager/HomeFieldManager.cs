using System.Collections.Concurrent;
using Maple2.Database.Storage;
using Maple2.Model.Game;
using Maple2.Model.Game.Pvp;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Game.Manager.Field;

public class HomeFieldManager : FieldManager {
    public long OwnerId => Home.AccountId;
    public Home Home { get; init; }

    public int ActiveArea => Home is null ? Constant.MinHomeArea : Home.IsPlanner ? Home.PlannerArea : Home.Area;
    public int ActiveHeight => Home is null ? 1 : Home.IsPlanner ? Home.PlannerHeight : Home.Height;

    // Reads the current plot area, height, and the plot's published immutable walk-space snapshot.
    // Lock-free and allocation-free on the field tick thread: session threads publish a fresh
    // snapshot via Plot.MarkCubesChanged() while they already hold plot.EditLock.
    public bool TryGetWalkSpace(out int area, out int height, out IReadOnlyDictionary<(int X, int Y, int Z), HomePlotWalkRules.CubeEntry> cubes) {
        area = ActiveArea;
        height = ActiveHeight;
        cubes = Plot.WalkSpaceSnapshot.Empty.Cubes;
        if (Home is null) {
            return false;
        }
        Plot? plot = Plots.TryGetValue(Home.Indoor.Number, out Plot? indoor) ? indoor : Plots.Values.FirstOrDefault();
        if (plot is not null) {
            cubes = plot.WalkSpace.Cubes;
        }
        return true;
    }

    private HomeTraps[]? traps;
    // What the home's trap and npc cubes do. Made on first use: a field built without its constructor (the tests) has none.
    public HomeTraps Traps => LazyInitializer.EnsureInitialized(ref traps, () => [new HomeTraps(this)])[0];

    protected override void UpdateHomeTraps() {
        _ = Traps;
        UpdateEach(traps!);
    }

    public HomeSurvey? HomeSurvey { get; private set; }

    // The PvP control dialog's last choices in this home (HomeAction 14, 1), shown when the owner opens it again. Kept
    // with the field (chosen here: the client keeps none and the home row has no place for them); all 0 at first,
    // as the dialog starts.
    public HomePvpSettings PvpSettings { get; private set; } = HomePvpSettings.Default;
    private readonly object pvpMutex = new();

    // The owner's start: no match while one runs or a trigger's PvP zone is set. The choices are kept either way.
    public bool StartPvp(HomePvpSettings settings) {
        lock (pvpMutex) {
            PvpSettings = settings;
            if (PvpZone != null) {
                return false;
            }
            var match = new HomePvpField(this, settings, FieldTick);
            PvpZone = match;
            match.Started();
            return true;
        }
    }

    // The owner's console during a match ends it; false when none runs (or it ended just now), so the dialog opens.
    public bool StopPvp() {
        return PvpZone is HomePvpField match && match.Stop();
    }

    // The match is over: the field is free for the next.
    internal void EndPvp(HomePvpField match) {
        lock (pvpMutex) {
            if (PvpZone == match) {
                PvpZone = null;
            }
        }
    }

    private readonly int roomId;
    // The cube rows of each plot (by number) as this field loaded them or last saved them (CommitPlot).
    // Made on first use: a field built without its constructor (the tests) has none.
    // Per plot number; a plot's set is replaced under that plot's edit lock, and read under it.
    private ConcurrentDictionary<int, HashSet<long>>? savedCubes;

    public HomeFieldManager(Home home, MapMetadata mapMetadata, UgcMapMetadata ugcMetadata, MapEntityMetadata entities, NpcMetadataStorage npcMetadata, int roomId)
        : base(mapMetadata, ugcMetadata, entities, npcMetadata) {
        this.roomId = roomId;
        Home = home;
    }

    public override void Init() {
        base.Init();
        LoadPlots();
    }

    // The home's plots and cubes as the database has them.
    internal void LoadPlots() {
        using GameStorage.Request db = GameStorage.Context();
        foreach (Plot plot in db.LoadPlotsForMap(MapId, OwnerId)) {
            // If roomId is -1, it's a planner plot and should start empty.
            if (roomId == -1) {
                plot.Cubes.Clear();
                plot.LeftOut.Clear();
                plot.UnknownRows.Clear();
            }
            plot.MarkCubesChanged();
            Plots[plot.Number] = plot;
            Saved(plot);

            SpawnCubePortals(plot);

            plot.Cubes.Values
                .Where(plotCube => plotCube.Interact != null)
                .ToList()
                .ForEach(plotCube => AddFieldFunctionInteract(plotCube, plot));

            foreach (PlotCube plotCube in plot.Cubes.Values) {
                AddMaid(plotCube, plot);
            }
        }
    }

    // Called at the load, before anyone can edit the plot, and by a save under the plot's edit lock.
    internal void Saved(Plot plot) {
        LazyInitializer.EnsureInitialized(ref savedCubes)[plot.Number] = plot.Cubes.Values.Select(cube => cube.Id).Where(id => id < Constant.FurnishingBaseId).ToHashSet();
    }

    // The cubes of this field are not the home's any more: the database has a cube row this field neither holds nor
    // loaded or saved, or has lost one it holds, or a held cube's row has another rotation or other settings. Something other than this
    // field wrote the home's cubes since: a model house (InitNewHome) or an interior package applied elsewhere, or a
    // save, a rotation or a changed setting from another instance. A field's own place, remove, rotation and settings write
    // their rows at once (HousingManager.CreateCube, DeleteCube, TryRotateCube, StoreCubeSettings; a setting that could
    // not be written is in Plot.UnstoredSettings), so its own edits leave it current. Entering such a
    // field showed the old cubes, and the owner's leave saved them over the home's (SaveCubes deletes every row the
    // list does not hold).
    public bool Outdated(GameStorage.Request db) {
        List<Plot> plots;
        lock (Plots) {
            plots = Plots.Values.ToList();
        }
        foreach (Plot plot in plots) {
            if (plot.IsPlanner || plot.Id == 0) {
                continue;
            }
            // Under the plot's edit lock: a place or a remove writes its row and changes the cube list in it, so the
            // rows and the held cubes are read at one point (and the list is not changed while it is read).
            lock (plot.EditLock) {
                if (Outdated(db, plot, out _)) {
                    return true;
                }
            }
        }
        return false;
    }

    // The same for one plot, called under its edit lock; rows gets the plot's cube row ids as read. The plot's stray
    // rows (a delete that failed) count as saved: the next save deletes them. So do the cubes the load left off
    // and the rows of unknown items.
    internal bool Outdated(GameStorage.Request db, Plot plot, out HashSet<long> rows) {
        List<PlotCube> cubes = plot.Cubes.Values.Where(cube => cube.Id < Constant.FurnishingBaseId).ToList();
        HashSet<long> held = cubes.Select(cube => cube.Id).ToHashSet();
        Dictionary<long, float> rotations = db.GetCubeRotations(plot.Id);
        rows = rotations.Keys.ToHashSet();
        HashSet<long> saved = [.. savedCubes?.GetValueOrDefault(plot.Number) ?? [], .. plot.StrayRows, .. plot.LeftOut.Select(cube => cube.Id), .. plot.UnknownRows];
        if (Outdated(saved, held, rows)) {
            return true;
        }
        // Another instance turned a cube: same rows, another rotation.
        if (cubes.Any(cube => rotations.TryGetValue(cube.Id, out float rotation) && Math.Abs(rotation - cube.Rotation) > 0.01f)) {
            return true;
        }
        // Or it changed the settings of a portal or a notice. A row without the setting (an older one) says nothing.
        List<PlotCube> withSettings = cubes.Where(cube => !plot.UnstoredSettings.Contains(cube.Id)
            && (cube.Interact?.PortalSettings is not null || cube.Interact?.NoticeSettings is not null)).ToList();
        if (withSettings.Count == 0) {
            return false;
        }
        Dictionary<long, (CubePortalSettings? Portal, CubeNoticeSettings? Notice)> settings = db.GetCubeSettings(withSettings.Select(cube => cube.Id).ToList());
        return withSettings.Any(cube => settings.TryGetValue(cube.Id, out (CubePortalSettings? Portal, CubeNoticeSettings? Notice) row)
            && ((cube.Interact!.PortalSettings is { } portal && row.Portal is not null && !SameSettings(portal, row.Portal))
                || (cube.Interact.NoticeSettings is { } notice && row.Notice is not null && !SameSettings(notice, row.Notice))));
    }

    public static bool Outdated(IReadOnlySet<long> saved, IReadOnlySet<long> held, IReadOnlySet<long> rows) {
        return rows.Any(id => !saved.Contains(id) && !held.Contains(id)) || held.Any(id => !rows.Contains(id));
    }

    public void SetHomeSurvey(HomeSurvey survey) {
        HomeSurvey = survey;
    }

    public void RemoveHomeSurvey() {
        HomeSurvey = null;
    }
}
