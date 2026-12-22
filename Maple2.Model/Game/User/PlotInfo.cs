using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Model.Game;

public class PlotInfo {
    public readonly UgcMapGroup Metadata;

    public long Id { get; set; }
    public long OwnerId { get; set; }
    private string? name;
    public string Name {
        get => name ?? string.Empty;
        set {
            if (!string.IsNullOrWhiteSpace(value)) {
                name = value;
            }
        }
    }
    public int MapId { get; set; }
    public int Number { get; init; }
    public int ApartmentNumber { get; init; }

    public long ExpiryTime { get; set; }

    public PlotMode PlotMode { get; set; }

    public bool IsPlanner => PlotMode is PlotMode.DecorPlanner or PlotMode.BlueprintPlanner or PlotMode.ModelHome;


    public PlotInfo(UgcMapGroup metadata) {
        Metadata = metadata;
    }

    // For a home whose making was not stored: the setter of Name keeps the name it has.
    public void ClearName() => name = null;

    // Takes what the plot's row holds, a name that is gone too (the setter of Name keeps the old one then).
    public void TakeStored(PlotInfo stored) {
        if (OwnerId != stored.OwnerId) {
            PlotMode = PlotMode.Normal;
        }
        Id = stored.Id;
        OwnerId = stored.OwnerId;
        name = stored.name;
        MapId = stored.MapId;
        ExpiryTime = stored.ExpiryTime;
    }

    public PlotState State {
        get {
            if (ExpiryTime > 0) {
                return OwnerId != 0 ? PlotState.Taken : PlotState.Pending;
            }
            if (ExpiryTime == 0) {
                return PlotState.Open;
            }

            return PlotState.Open; // return state=2?
        }
    }
}

public class Plot(UgcMapGroup metadata) : PlotInfo(metadata) {
    // Immutable walk-space snapshot published atomically when Cubes changes so the field tick
    // thread reads cube occupancy and solid-floor flags lock-free with zero allocations.
    public sealed record WalkSpaceSnapshot(int Version, IReadOnlyDictionary<(int X, int Y, int Z), HomePlotWalkRules.CubeEntry> Cubes) {
        public static readonly WalkSpaceSnapshot Empty = new(0, new Dictionary<(int X, int Y, int Z), HomePlotWalkRules.CubeEntry>());
    }

    // A field has one Plot object for each number as long as it lives: whoever holds one (a place that waits for its
    // edit lock) holds the plot of the field. A change of the row is taken into it (FieldManager.UpdateAllPlots).
    // Read by any thread, changed under EditLock.
    public readonly PlotCubes Cubes = new();
    // Held while a cube is placed, removed, rotated or replaced: the owner and its build helpers edit the
    // same plot from their own sessions. The lock order is at PlotCubes.
    public readonly object EditLock = new();
    // Rows of cubes this instance took off the plot but could not delete (a place refused after its row was written,
    // a remove): the instance's next save deletes them. Read and changed under EditLock.
    public readonly HashSet<long> StrayRows = [];
    // Cubes the load left off the plot, as an older one stands on the same cell (GameStorage.ToPlot). Their rows stay
    // until the owner gets the cubes back (HousingManager.ReturnLeftOut). Read and changed under EditLock.
    public readonly List<PlotCube> LeftOut = [];
    // Cube rows whose item this server's data does not have (GameStorage.ToPlot): no cube stands for them here, and no
    // save deletes them, so the cubes are there again once the data has the item. Read and changed under EditLock.
    public readonly HashSet<long> UnknownRows = [];
    // Cubes whose portal or notice settings were changed here and could not be written: their rows have older settings
    // until the next save (HousingManager.StoreCubeSettings). Read and changed under EditLock.
    public readonly HashSet<long> UnstoredSettings = [];
    // An outdoor plot: a place or a remove ended without the database saying whether it was stored, so the cubes here
    // may not be the stored ones. Nothing of the plot is saved until its rows are read again (FieldManager.SettlePlot).
    // Read and changed under EditLock.
    public bool Unsettled;

    private int cubeVersion;
    private volatile WalkSpaceSnapshot walkSpace = WalkSpaceSnapshot.Empty;

    public int CubeVersion => Volatile.Read(ref cubeVersion);
    public WalkSpaceSnapshot WalkSpace => walkSpace;

    // Called under EditLock (or during single-threaded plot load) right after mutating Cubes.
    // Bumps CubeVersion and publishes a fresh immutable snapshot for lock-free field-thread reads.
    public void MarkCubesChanged() {
        int next = Interlocked.Increment(ref cubeVersion);
        IReadOnlyList<PlotCube> cubes = Cubes.Values;
        if (cubes.Count == 0) {
            walkSpace = new WalkSpaceSnapshot(next, WalkSpaceSnapshot.Empty.Cubes);
            return;
        }
        var dict = new Dictionary<(int X, int Y, int Z), HomePlotWalkRules.CubeEntry>(cubes.Count);
        foreach (PlotCube cube in cubes) {
            dict[(cube.Position.X, cube.Position.Y, cube.Position.Z)] =
                new HomePlotWalkRules.CubeEntry(cube.Id, cube.Metadata.Install?.IsSolidCube == true);
        }
        walkSpace = new WalkSpaceSnapshot(next, dict);
    }

    public void SetPlannerMode(PlotMode mode) {
        PlotMode = mode;
    }

    public override string ToString() {
        return $"Plot: {Number}, Owner: {OwnerId}, Name: {Name}, MapId: {MapId}, Expiry: {ExpiryTime}, Mode: {PlotMode}, State: {State}";
    }
}
