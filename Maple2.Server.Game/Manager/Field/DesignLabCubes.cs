using Maple2.Model.Common;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Game.Packets;

namespace Maple2.Server.Game.Manager.Field;

// The cubes of a design lab room: housing cubes placed by the room's script or its owner's build tool, outside any
// plot. A cube is an item id at a cell with a rotation and nothing else: no inventory row, no item given back, no
// decoration score, exp or trophy. Every change goes to the players in the room (ResponseCube place/replace/remove/
// rotate, one LoadCubes for a fill), and a player who enters later gets the whole layer with the field's other cubes
// (LoadUgcMapHandler). Cleared by Play (Clear) and when the room closes (Close).
//
// Cells are cube units of the room (150 world units): x -49..24, y -48..25, z 0..23, the volume between the map's two
// bounding boxes. The room's own floor (x, y -4..0 at z 0) is not a cell to build on. Npcs walk the room's ingested
// navmesh and pass through these cubes until the navmesh is built from them.
//
// Script calls (fill/cube/uncube/uncube_at/uncube_all/cube_at): Place, Fill, Remove, RemoveAt, Clear and HandleAt. A
// handle is the cube's id, a plain integer; a removed cube's handle finds nothing, and a cube placed again at the same
// cell gets a new one. All calls are safe from any thread.
public sealed class DesignLabCubes {
    public const int Cap = 4000;
    public const int MinX = -49, MaxX = 24, MinY = -48, MaxY = 25, MinZ = 0, MaxZ = 23;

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
    }

    private readonly object sync = new();
    private readonly Dictionary<Vector3B, PlotCube> cells = new();
    private readonly Dictionary<long, PlotCube> handles = new();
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

    public static bool InBounds(int x, int y, int z) =>
        x is >= MinX and <= MaxX && y is >= MinY and <= MaxY && z is >= MinZ and <= MaxZ;

    // The 5x5 floor tiles the player starts on: they stay.
    public static bool IsStartFloor(int x, int y, int z) => z == 0 && x is >= -4 and <= 0 && y is >= -4 and <= 0;

    public static string Message(Result result) => result switch {
        Result.Taken => "That cell already holds a cube.",
        Result.Empty => "There is no cube in that cell.",
        Result.OutOfBounds => $"Cells are x {MinX}..{MaxX}, y {MinY}..{MaxY}, z {MinZ}..{MaxZ}.",
        Result.StartFloor => "The start floor stays.",
        Result.Cap => $"A room holds at most {Cap} cubes.",
        Result.NotCube => "That item is not a cube for the lab.",
        Result.Closed => "The room has closed.",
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

    private PlotCube Make(ItemMetadata metadata, in Vector3B cell, float rotation) {
        var cube = new PlotCube(metadata, Items.FurnishingManager.NextCubeId()) {
            Type = PlotCube.CubeType.Default,
            Position = cell,
            Rotation = rotation,
        };
        cells[cell] = cube;
        handles[cube.Id] = cube;
        return cube;
    }

    private void Forget(PlotCube cube) {
        cells.Remove(cube.Position);
        handles.Remove(cube.Id);
    }

    // One cube at a cell (script cube, build place/replace). by: the object id the packet names, the placing player's
    // for its own build tool (its place sound and guide), the room's for a script. replace: a taken cell gets the new
    // cube; otherwise a taken cell is refused.
    public Result Place(int itemId, int x, int y, int z, float rotation, int by, out PlotCube? cube, bool replace = false) {
        cube = null;
        Result check = Check(x, y, z);
        if (check != Result.Placed) return check;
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
                cube = Make(metadata, cell, rotation);
                packet = CubePacket.ReplaceCube(by, cube);
                result = Result.Replaced;
            } else {
                if (replace) return Result.Empty;
                if (cells.Count >= Cap) return Result.Cap;
                cube = Make(metadata, cell, rotation);
                packet = CubePacket.PlaceCube(by, cube);
                result = Result.Placed;
            }
            broadcast(packet);
        }
        return result;
    }

    // A box of cubes between two corners (either order), skipping taken cells and the start floor, until the cap. Both
    // corners must be in bounds. Sent as one LoadCubes, which adds cubes without clearing the field's others. placed:
    // the cubes put; the result is Cap when the cap stopped the fill, Placed otherwise (also when every cell was taken).
    public Result Fill(int itemId, int x1, int y1, int z1, int x2, int y2, int z2, float rotation, out int placed) {
        placed = 0;
        if (!InBounds(x1, y1, z1) || !InBounds(x2, y2, z2)) return Result.OutOfBounds;
        ItemMetadata? metadata = Cube(itemId);
        if (metadata == null) return Result.NotCube;

        List<PlotCube> added = [];
        Result result = Result.Placed;
        lock (sync) {
            if (closed) return Result.Closed;
            for (int z = Math.Min(z1, z2); z <= Math.Max(z1, z2) && result == Result.Placed; z++) {
                for (int y = Math.Min(y1, y2); y <= Math.Max(y1, y2) && result == Result.Placed; y++) {
                    for (int x = Math.Min(x1, x2); x <= Math.Max(x1, x2); x++) {
                        var cell = new Vector3B(x, y, z);
                        if (IsStartFloor(x, y, z) || cells.ContainsKey(cell)) continue;
                        if (cells.Count >= Cap) {
                            result = Result.Cap;
                            break;
                        }
                        added.Add(Make(metadata, cell, rotation));
                    }
                }
            }
            if (added.Count > 0) {
                broadcast(LoadCubesPacket.Load(added));
            }
        }
        placed = added.Count;
        return result;
    }

    // Turns a cube a quarter (the build tool's rotate).
    public Result Rotate(int x, int y, int z, bool clockwise, int by, out PlotCube? cube) {
        cube = null;
        if (!InBounds(x, y, z)) return Result.OutOfBounds;
        lock (sync) {
            if (closed) return Result.Closed;
            if (!cells.TryGetValue(new Vector3B(x, y, z), out cube)) return Result.Empty;
            cube.Rotate(clockwise);
            broadcast(CubePacket.RotateCube(by, cube));
        }
        return Result.Rotated;
    }

    // uncube(h): false for a dead or unknown handle.
    public bool Remove(long handle, int by) {
        lock (sync) {
            if (!handles.TryGetValue(handle, out PlotCube? cube)) return false;
            Forget(cube);
            broadcast(CubePacket.RemoveCube(by, cube.Position));
        }
        return true;
    }

    // uncube_at(x, y, z) and the build tool's remove.
    public Result RemoveAt(int x, int y, int z, int by) {
        if (!InBounds(x, y, z)) return Result.OutOfBounds;
        lock (sync) {
            if (!cells.TryGetValue(new Vector3B(x, y, z), out PlotCube? cube)) return Result.Empty;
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

    // uncube_all() and Play: every cube goes, one remove each (the client has no remove of many). The count removed.
    public int Clear(int by) {
        lock (sync) {
            int count = cells.Count;
            foreach (PlotCube cube in cells.Values) {
                broadcast(CubePacket.RemoveCube(by, cube.Position));
            }
            cells.Clear();
            handles.Clear();
            return count;
        }
    }

    // The room closes: the layer empties without packets (no one is left) and takes no more cubes.
    public void Close() {
        lock (sync) {
            closed = true;
            cells.Clear();
            handles.Clear();
        }
    }

    // The cubes for a player who enters (LoadCubes with the field's plot cubes), plot 0.
    public List<PlotCube> Snapshot() {
        lock (sync) {
            return cells.Values.ToList();
        }
    }
}
