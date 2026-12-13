namespace Maple2.Server.Game.Manager.Field.DesignLab;

// One cube cell of the room: x/y on the ground, z up (DesignLabCells).
public readonly record struct LabCell(int X, int Y, int Z);

// Who placed a cube: the owner by hand (the build tool) or a script. Scripts remove only their own cubes.
public enum LabCubeOrigin { Hand, Script }

// The room's cube layer as the script API sees it. The room checks bounds, the map's own floor, rotation and the cap;
// the layer keeps the cells and their handles and shows them to the players in the room.
public interface ILabCubes {
    // Every cube of the room, by hand or by a script (the cap counts them all).
    int Count { get; }

    // The cubes a script placed.
    int ScriptCount { get; }

    // false: the cell is taken (nothing placed).
    bool TryPlace(long handle, int itemId, LabCell cell, int rotation, LabCubeOrigin origin);

    // false: no cube has that handle, or (scriptOnly) the cube was placed by hand.
    bool Remove(long handle, bool scriptOnly);

    // The cube's handle at the cell, or null.
    long? HandleAt(LabCell cell);

    // Removes the script's cubes (scriptOnly) or every cube; the number removed.
    int Clear(bool scriptOnly);
}

// Until the field's cube layer exists, an in-memory stand-in: it keeps the cells, handles, taken-cell answers and the
// count, and sends nothing, so no player sees a cube yet.
public sealed class LabCubeStub : ILabCubes {
    private readonly Dictionary<LabCell, long> byCell = new();
    private readonly Dictionary<long, Cube> byHandle = new();

    private readonly record struct Cube(LabCell Cell, int ItemId, int Rotation, LabCubeOrigin Origin);

    public int Count => byHandle.Count;
    public int ScriptCount { get; private set; }

    public bool TryPlace(long handle, int itemId, LabCell cell, int rotation, LabCubeOrigin origin) {
        if (byHandle.ContainsKey(handle) || !byCell.TryAdd(cell, handle)) {
            return false;
        }
        byHandle[handle] = new Cube(cell, itemId, rotation, origin);
        if (origin == LabCubeOrigin.Script) {
            ScriptCount++;
        }
        return true;
    }

    public bool Remove(long handle, bool scriptOnly) {
        if (!byHandle.TryGetValue(handle, out Cube cube) || scriptOnly && cube.Origin != LabCubeOrigin.Script) {
            return false;
        }
        byHandle.Remove(handle);
        byCell.Remove(cube.Cell);
        if (cube.Origin == LabCubeOrigin.Script) {
            ScriptCount--;
        }
        return true;
    }

    public long? HandleAt(LabCell cell) => byCell.TryGetValue(cell, out long handle) ? handle : null;

    public int Clear(bool scriptOnly) {
        List<long> gone = byHandle.Where(entry => !scriptOnly || entry.Value.Origin == LabCubeOrigin.Script)
            .Select(entry => entry.Key).ToList();
        foreach (long handle in gone) {
            Remove(handle, scriptOnly: false);
        }
        return gone.Count;
    }

    // The item placed with the handle (tests).
    internal int? ItemOf(long handle) => byHandle.TryGetValue(handle, out Cube cube) ? cube.ItemId : null;
}
