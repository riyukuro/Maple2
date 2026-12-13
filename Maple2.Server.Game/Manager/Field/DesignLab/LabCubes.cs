namespace Maple2.Server.Game.Manager.Field.DesignLab;

// One cube cell of the room: x/y on the ground, z up (DesignLabCells).
public readonly record struct LabCell(int X, int Y, int Z);

// The room's cube layer as the script API sees it. The room checks bounds, the map's own floor, rotation and the cap;
// the layer keeps the cells and their handles and shows them to the players in the room.
public interface ILabCubes {
    int Count { get; }

    // false: the cell is taken (nothing placed).
    bool TryPlace(long handle, int itemId, LabCell cell, int rotation);

    // false: no cube has that handle.
    bool Remove(long handle);

    // The cube's handle at the cell, or null.
    long? HandleAt(LabCell cell);

    // Removes every cube; the number removed.
    int Clear();
}

// Until the field's cube layer exists, an in-memory stand-in: it keeps the cells, handles, taken-cell answers and the
// count, and sends nothing, so no player sees a cube yet.
public sealed class LabCubeStub : ILabCubes {
    private readonly Dictionary<LabCell, long> byCell = new();
    private readonly Dictionary<long, (LabCell Cell, int ItemId, int Rotation)> byHandle = new();

    public int Count => byHandle.Count;

    public bool TryPlace(long handle, int itemId, LabCell cell, int rotation) {
        if (!byCell.TryAdd(cell, handle)) {
            return false;
        }
        byHandle[handle] = (cell, itemId, rotation);
        return true;
    }

    public bool Remove(long handle) {
        if (!byHandle.Remove(handle, out (LabCell Cell, int ItemId, int Rotation) cube)) {
            return false;
        }
        byCell.Remove(cube.Cell);
        return true;
    }

    public long? HandleAt(LabCell cell) => byCell.TryGetValue(cell, out long handle) ? handle : null;

    public int Clear() {
        int count = byHandle.Count;
        byCell.Clear();
        byHandle.Clear();
        return count;
    }

    // The item placed with the handle (tests).
    internal int? ItemOf(long handle) => byHandle.TryGetValue(handle, out (LabCell Cell, int ItemId, int Rotation) cube) ? cube.ItemId : null;
}
