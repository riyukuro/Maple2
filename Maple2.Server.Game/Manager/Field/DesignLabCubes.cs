using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Game.Manager.Field;

// The cubes of a design lab room: housing cubes placed by the room's script or its owner's build tool, outside any
// plot. A cube is an item id at a cell with a rotation of 0, 90, 180 or 270 (other angles are refused; -90 and 360
// wrap) and nothing else: no inventory row, no item given back, no decoration score, exp or trophy. Every change goes to the players in the room (ResponseCube place/replace/remove/
// rotate, one LoadCubes for a fill), and a player who enters later gets the whole layer with the field's other cubes
// (LoadUgcMapHandler, SendTo). Each cube remembers who put it: the owner's hand (the build tool, /designlab) or the
// room's script. The script's reset and uncube_all take only the script's cubes (Clear(scriptOnly: true)); the
// owner's stay until /designlab uncube (Clear) or the room closes (Close).
//
// Cells are cube units of the room (150 world units): x -24..0, y -24..0, z 0..23, the room the map's walls close in
// (invisible walls at x 1 and y 1, a ceiling at z 24; the map's bounding boxes reach far past them). The room's own
// floor (x, y -4..0 at z 0) is not a cell to build on. Npcs walk a navmesh built from the map and these cubes at each
// Start (FieldManager.RebuildNavigation); a cube placed since counts from the next.
//
// Script calls (fill/cube/uncube/uncube_at/uncube_all/cube_at): Place and Fill with Origin.Script, Remove, RemoveAt,
// Clear(scriptOnly: true) and HandleAt. A handle is the cube's id, a plain integer; a removed cube's handle finds
// nothing, and a cube placed again at the same cell gets a new one. A fill is all or nothing: when the free cells of
// its box do not fit under the cap, no cube is put. All calls are safe from any thread.
public sealed class DesignLabCubes {
    public const int Cap = 4000;
    public const int MinX = -24, MaxX = 0, MinY = -24, MaxY = 0, MinZ = 0, MaxZ = 23;

    // Who put a cube: the owner's build tool or /designlab (Hand), or the room's script (Script).
    public enum Origin {
        Hand,
        Script,
    }

    public enum Result {
        Placed,
        Replaced,
        Rotated,
        Removed,
        // The cell holds a cube (a place), or holds none (a replace, rotate or remove).
        Taken,
        Empty,
        OutOfBounds,
        StartFloor,
        Cap,
        // Not a housing cube item, or one that only works in a home (a portal or a maid).
        NotCube,
        // The room closed.
        Closed,
        // A rotation that is not a quarter turn (45, NaN, infinity).
        BadRotation,
        // A script's remove (scriptOnly) of a cube the owner placed by hand: scripts never delete those.
        HandCube,
    }

    private readonly object sync = new();
    private readonly Dictionary<Vector3B, PlotCube> cells = new();
    private readonly Dictionary<long, PlotCube> handles = new();
    private readonly HashSet<long> scripted = new();
    private readonly Func<int, ItemMetadata?> items;
    private readonly Action<ByteWriter> broadcast;
    private bool closed;

    // items: the item data of an id (null when none); broadcast: sends a packet to everyone in the room.
    public DesignLabCubes(Func<int, ItemMetadata?> items, Action<ByteWriter> broadcast) {
        this.items = items;
        this.broadcast = broadcast;
    }

    public int Count {
        get {
            lock (sync) return cells.Count;
        }
    }

    // The cubes the room's script put (uncube_all draws its units by them).
    public int ScriptCount {
        get {
            lock (sync) return scripted.Count;
        }
    }

    public static bool InBounds(int x, int y, int z) =>
        x is >= MinX and <= MaxX && y is >= MinY and <= MaxY && z is >= MinZ and <= MaxZ;

    // The 5x5 floor tiles the player starts on: they stay.
    public static bool IsStartFloor(int x, int y, int z) => z == 0 && x is >= -4 and <= 0 && y is >= -4 and <= 0;

    // 0, 90, 180 or 270 after wrapping (-90 is 270, 360 is 0); null for any other value (45, NaN, infinity).
    public static float? CubeRotation(float rotation) {
        if (!float.IsFinite(rotation) || rotation % 90 != 0) return null;
        return (rotation % 360 + 360) % 360;
    }

    public static string Message(Result result) => result switch {
        Result.Taken => "That cell already holds a cube.",
        Result.Empty => "There is no cube in that cell.",
        Result.OutOfBounds => $"Cells are x {MinX}..{MaxX}, y {MinY}..{MaxY}, z {MinZ}..{MaxZ}.",
        Result.StartFloor => "The start floor stays.",
        Result.Cap => $"A room holds at most {Cap} cubes.",
        Result.NotCube => "That item is not a cube for the lab.",
        Result.Closed => "The room has closed.",
        Result.BadRotation => "Rotation is 0, 90, 180 or 270.",
        Result.HandCube => "A script cannot remove a cube placed by hand.",
        _ => string.Empty,
    };

    // Housing cube items only. A portal and a maid only work in a home.
    private ItemMetadata? Cube(int itemId) {
        ItemMetadata? metadata = items(itemId);
        if (metadata?.Install is null || metadata.Housing is null) return null;
        if (metadata.Install.IndoorPortal || metadata.Housing.MaidId != 0 || itemId == Constant.PortalEntryId) return null;
        return metadata;
    }

    private Result Check(int x, int y, int z) {
        if (!InBounds(x, y, z)) return Result.OutOfBounds;
        return IsStartFloor(x, y, z) ? Result.StartFloor : Result.Placed;
    }

    private PlotCube Make(ItemMetadata metadata, in Vector3B cell, float rotation, Origin origin) {
        var cube = new PlotCube(metadata, Items.FurnishingManager.NextCubeId()) {
            Type = PlotCube.CubeType.Default,
            Position = cell,
            Rotation = rotation,
        };
        cells[cell] = cube;
        handles[cube.Id] = cube;
        if (origin == Origin.Script) {
            scripted.Add(cube.Id);
        }
        return cube;
    }

    private void Forget(PlotCube cube) {
        cells.Remove(cube.Position);
        handles.Remove(cube.Id);
        scripted.Remove(cube.Id);
    }

    // One cube at a cell (script cube, build place/replace). by: the object id the packet names, the placing player's
    // for its own build tool (its place sound and guide), the room's for a script. replace: a taken cell gets the new
    // cube; otherwise a taken cell is refused. origin: who puts it (the new cube's, on a replace).
    public Result Place(int itemId, int x, int y, int z, float rotation, int by, out PlotCube? cube, bool replace = false, Origin origin = Origin.Hand) {
        cube = null;
        Result check = Check(x, y, z);
        if (check != Result.Placed) return check;
        if (CubeRotation(rotation) is not float turn) return Result.BadRotation;
        ItemMetadata? metadata = Cube(itemId);
        if (metadata == null) return Result.NotCube;

        var cell = new Vector3B(x, y, z);
        ByteWriter packet;
        Result result;
        lock (sync) {
            if (closed) return Result.Closed;
            if (cells.TryGetValue(cell, out PlotCube? old)) {
                if (!replace) return Result.Taken;
                Forget(old);
                cube = Make(metadata, cell, turn, origin);
                packet = CubePacket.ReplaceCube(by, cube);
                result = Result.Replaced;
            } else {
                if (replace) return Result.Empty;
                if (cells.Count >= Cap) return Result.Cap;
                cube = Make(metadata, cell, turn, origin);
                packet = CubePacket.PlaceCube(by, cube);
                result = Result.Placed;
            }
            broadcast(packet);
        }
        return result;
    }

    // A box of cubes between two corners (either order), skipping taken cells and the start floor. Both corners must be
    // in bounds. All or nothing: when the box's free cells do not fit under the cap, the result is Cap and no cube is put.
    // Sent as one LoadCubes, which adds cubes without clearing the field's others. placed: the cubes put (0 when every
    // cell was taken).
    public Result Fill(int itemId, int x1, int y1, int z1, int x2, int y2, int z2, float rotation, out int placed, Origin origin = Origin.Hand) {
        placed = 0;
        if (!InBounds(x1, y1, z1) || !InBounds(x2, y2, z2)) return Result.OutOfBounds;
        if (CubeRotation(rotation) is not float turn) return Result.BadRotation;
        ItemMetadata? metadata = Cube(itemId);
        if (metadata == null) return Result.NotCube;

        lock (sync) {
            if (closed) return Result.Closed;
            int room = Cap - cells.Count;
            int free = 0;
            foreach (Vector3B _ in FreeCells(x1, y1, z1, x2, y2, z2)) {
                if (++free > room) return Result.Cap;
            }
            if (free == 0) return Result.Placed;

            List<PlotCube> added = new(free);
            foreach (Vector3B cell in FreeCells(x1, y1, z1, x2, y2, z2).ToList()) {
                added.Add(Make(metadata, cell, turn, origin));
            }
            broadcast(LoadCubesPacket.Load(added));
            placed = added.Count;
        }
        return Result.Placed;
    }

    // The empty cells of a box, without the start floor; under the lock.
    private IEnumerable<Vector3B> FreeCells(int x1, int y1, int z1, int x2, int y2, int z2) {
        for (int z = Math.Min(z1, z2); z <= Math.Max(z1, z2); z++) {
            for (int y = Math.Min(y1, y2); y <= Math.Max(y1, y2); y++) {
                for (int x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++) {
                    var cell = new Vector3B(x, y, z);
                    if (!IsStartFloor(x, y, z) && !cells.ContainsKey(cell)) {
                        yield return cell;
                    }
                }
            }
        }
    }

    // Turns a cube a quarter (the build tool's rotate).
    public Result Rotate(int x, int y, int z, bool clockwise, int by, out PlotCube? cube) {
        cube = null;
        if (!InBounds(x, y, z)) return Result.OutOfBounds;
        if (IsStartFloor(x, y, z)) return Result.StartFloor;
        lock (sync) {
            if (closed) return Result.Closed;
            if (!cells.TryGetValue(new Vector3B(x, y, z), out cube)) return Result.Empty;
            cube.Rotate(clockwise);
            broadcast(CubePacket.RotateCube(by, cube));
        }
        return Result.Rotated;
    }

    // uncube(h): false for a dead or unknown handle, and with scriptOnly (a script's call) for a cube placed by hand.
    public bool Remove(long handle, int by, bool scriptOnly = false) {
        lock (sync) {
            if (!handles.TryGetValue(handle, out PlotCube? cube)) return false;
            if (scriptOnly && !scripted.Contains(cube.Id)) return false;
            Forget(cube);
            broadcast(CubePacket.RemoveCube(by, cube.Position));
        }
        return true;
    }

    // uncube_at(x, y, z) (scriptOnly: a cube placed by hand stays, HandCube) and the build tool's remove.
    public Result RemoveAt(int x, int y, int z, int by, bool scriptOnly = false) {
        if (!InBounds(x, y, z)) return Result.OutOfBounds;
        if (IsStartFloor(x, y, z)) return Result.StartFloor;
        lock (sync) {
            if (!cells.TryGetValue(new Vector3B(x, y, z), out PlotCube? cube)) return Result.Empty;
            if (scriptOnly && !scripted.Contains(cube.Id)) return Result.HandCube;
            Forget(cube);
            broadcast(CubePacket.RemoveCube(by, cube.Position));
        }
        return Result.Removed;
    }

    // cube_at(x, y, z): the handle, or null for an empty cell or one out of bounds.
    public long? HandleAt(int x, int y, int z) {
        if (!InBounds(x, y, z)) return null;
        lock (sync) {
            return cells.TryGetValue(new Vector3B(x, y, z), out PlotCube? cube) ? cube.Id : null;
        }
    }

    // /designlab uncube: every cube goes; scriptOnly (uncube_all() and the script's reset): only the script's cubes, the
    // owner's stay. One remove each (the client has no remove of many). The count removed.
    public int Clear(int by, bool scriptOnly = false) {
        lock (sync) {
            List<PlotCube> gone = scriptOnly ? cells.Values.Where(cube => scripted.Contains(cube.Id)).ToList() : cells.Values.ToList();
            foreach (PlotCube cube in gone) {
                Forget(cube);
                broadcast(CubePacket.RemoveCube(by, cube.Position));
            }
            return gone.Count;
        }
    }

    // The room closes: the layer empties without packets (no one is left) and takes no more cubes.
    public void Close() {
        lock (sync) {
            closed = true;
            cells.Clear();
            handles.Clear();
            scripted.Clear();
        }
    }

    // A player who enters gets the layer as its own LoadCubes (plot 0, after the plots' one: a load adds), sent under the
    // layer's lock so no change can fall between the cubes read and the cubes sent.
    public void SendTo(Action<ByteWriter> send) {
        lock (sync) {
            if (cells.Count > 0) {
                send(LoadCubesPacket.Load(cells.Values.ToList()));
            }
        }
    }

    // The cubes the owner placed by hand, as a project keeps them (a project's script puts its own cubes again).
    public List<UgdCube> HandCubes() {
        lock (sync) {
            return cells.Values.Where(cube => !scripted.Contains(cube.Id))
                .Select(cube => new UgdCube(cube.ItemId, cube.Position.X, cube.Position.Y, cube.Position.Z, (byte) ((int) cube.Rotation / 90 % 4)))
                .ToList();
        }
    }

    // A project's cubes in place of every cube now (a project's load and Start): each cube goes (one remove each), then
    // the project's go in as the owner's (Origin.Hand) in one LoadCubes. A cube the room would refuse (out of bounds,
    // the start floor, a turn past 3, not a cube item, a second one in a cell, past the cap) is skipped and counted in
    // skipped. The count put; -1 when the room has closed.
    public int Reset(IEnumerable<UgdCube> project, int by, out int skipped) {
        skipped = 0;
        lock (sync) {
            if (closed) return -1;
            foreach (PlotCube cube in cells.Values.ToList()) {
                Forget(cube);
                broadcast(CubePacket.RemoveCube(by, cube.Position));
            }
            List<PlotCube> added = [];
            foreach (UgdCube cube in project) {
                ItemMetadata? metadata = cube.Turns > 3 ? null : Cube(cube.ItemId);
                var cell = new Vector3B(cube.X, cube.Y, cube.Z);
                if (metadata == null || Check(cube.X, cube.Y, cube.Z) != Result.Placed || cells.ContainsKey(cell) || cells.Count >= Cap) {
                    skipped++;
                    continue;
                }
                added.Add(Make(metadata, cell, cube.Rotation, Origin.Hand));
            }
            if (added.Count > 0) {
                broadcast(LoadCubesPacket.Load(added));
            }
            return added.Count;
        }
    }

    // The cubes now, plot 0.
    public List<PlotCube> Snapshot() {
        lock (sync) {
            return cells.Values.ToList();
        }
    }
}
