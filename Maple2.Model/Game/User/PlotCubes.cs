using System.Collections;
using System.Diagnostics.CodeAnalysis;
using Maple2.Model.Common;

namespace Maple2.Model.Game;

// The cubes of a plot by their cell. Any thread may read them at any time, with or without the plot's edit lock: each
// read has the cubes of one moment (Values and an iteration are a copy, in the order of placing, that later changes
// leave alone). Two reads can differ: who decides on what is there and then changes it holds Plot.EditLock over both.
//
// Lock order, outer first:
//   1. Plot.EditLock, one plot at a time: every change of the cubes. Not held while waiting for the field's thread.
//   2. the session's Item lock (storage and bag)
//   3. the lock of a mannequin, or of the Home (its budget)
//   4. the gate here: held for one read or one change only, and nothing else is locked or called in it.
// A reader without the edit lock needs none of 1 to 3, so it cannot wait for a store another session makes under them.
public sealed class PlotCubes : IReadOnlyDictionary<Vector3B, PlotCube> {
    private readonly object gate = new();
    private readonly Dictionary<Vector3B, PlotCube> cubes = new();
    // The last copy made of the cubes, null once they changed.
    private KeyValuePair<Vector3B, PlotCube>[]? copy;
    private PlotCube[]? values;

    public int Count {
        get {
            lock (gate) {
                return cubes.Count;
            }
        }
    }

    public IReadOnlyList<PlotCube> Values {
        get {
            lock (gate) {
                return values ??= cubes.Values.ToArray();
            }
        }
    }

    public IEnumerable<Vector3B> Keys => Copy().Select(entry => entry.Key);

    IEnumerable<PlotCube> IReadOnlyDictionary<Vector3B, PlotCube>.Values => Values;

    public PlotCube this[Vector3B cell] {
        get {
            lock (gate) {
                return cubes[cell];
            }
        }
        set {
            lock (gate) {
                cubes[cell] = value;
                Changed();
            }
        }
    }

    public bool ContainsKey(Vector3B cell) {
        lock (gate) {
            return cubes.ContainsKey(cell);
        }
    }

    public bool TryGetValue(Vector3B cell, [MaybeNullWhen(false)] out PlotCube cube) {
        lock (gate) {
            return cubes.TryGetValue(cell, out cube);
        }
    }

    public void Add(Vector3B cell, PlotCube cube) {
        lock (gate) {
            cubes.Add(cell, cube);
            Changed();
        }
    }

    public bool TryAdd(Vector3B cell, PlotCube cube) {
        lock (gate) {
            if (!cubes.TryAdd(cell, cube)) {
                return false;
            }
            Changed();
            return true;
        }
    }

    public bool Remove(Vector3B cell) => Remove(cell, out _);

    public bool Remove(Vector3B cell, [MaybeNullWhen(false)] out PlotCube cube) {
        lock (gate) {
            if (!cubes.Remove(cell, out cube)) {
                return false;
            }
            Changed();
            return true;
        }
    }

    public void Clear() {
        lock (gate) {
            cubes.Clear();
            Changed();
        }
    }

    public IEnumerator<KeyValuePair<Vector3B, PlotCube>> GetEnumerator() => ((IEnumerable<KeyValuePair<Vector3B, PlotCube>>) Copy()).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    private KeyValuePair<Vector3B, PlotCube>[] Copy() {
        lock (gate) {
            return copy ??= cubes.ToArray();
        }
    }

    private void Changed() {
        copy = null;
        values = null;
    }
}
