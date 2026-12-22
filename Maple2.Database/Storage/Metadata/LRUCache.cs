using System.Diagnostics.CodeAnalysis;

// The namespace and the names of the package this replaces.
namespace Caching;

/// <summary>
/// Keeps up to capacity values and drops the evictCount least recently used ones when a new key does not fit. A hit
/// costs the same whatever the cache holds: the package compared the key with every key held, under the lock all fields
/// and sessions wait for (0.18 ms for an item with all items held).
/// </summary>
public class LRUCache<TKey, TValue> : IDisposable where TKey : notnull {
    private readonly int capacity;
    private readonly int evictCount;
    private readonly object mutex = new();
    private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> nodes = new();
    // The most recently used first.
    private readonly LinkedList<(TKey Key, TValue Value)> used = [];

    public LRUCache(int capacity, int evictCount) {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(evictCount, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(evictCount, capacity);
        this.capacity = capacity;
        this.evictCount = evictCount;
    }

    public bool TryGet(TKey key, [MaybeNullWhen(false)] out TValue value) {
        lock (mutex) {
            if (!nodes.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? node)) {
                value = default;
                return false;
            }
            Use(node);
            value = node.Value.Value;
            return true;
        }
    }

    public void AddReplace(TKey key, TValue value) {
        lock (mutex) {
            if (nodes.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? node)) {
                node.Value = (key, value);
                Use(node);
                return;
            }
            Add(key, value);
        }
    }

    // The value held for the key, or else this one, which is held from here on. Callers keep what they are given, so a
    // row read again must not take the place of the one they have.
    public TValue GetOrAdd(TKey key, TValue value) {
        lock (mutex) {
            if (nodes.TryGetValue(key, out LinkedListNode<(TKey Key, TValue Value)>? node)) {
                Use(node);
                return node.Value.Value;
            }
            Add(key, value);
            return value;
        }
    }

    public void Remove(TKey key) {
        lock (mutex) {
            if (nodes.Remove(key, out LinkedListNode<(TKey Key, TValue Value)>? node)) {
                used.Remove(node);
            }
        }
    }

    public void Clear() {
        lock (mutex) {
            nodes.Clear();
            used.Clear();
        }
    }

    public void Dispose() {
        Clear();
        GC.SuppressFinalize(this);
    }

    public int Count() {
        lock (mutex) {
            return nodes.Count;
        }
    }

    // A copy.
    public Dictionary<TKey, TValue> All() {
        lock (mutex) {
            return nodes.ToDictionary(entry => entry.Key, entry => entry.Value.Value.Value);
        }
    }

    // Under the lock.
    private void Use(LinkedListNode<(TKey Key, TValue Value)> node) {
        if (used.First != node) {
            used.Remove(node);
            used.AddFirst(node);
        }
    }

    // Under the lock.
    private void Add(TKey key, TValue value) {
        if (nodes.Count >= capacity) {
            for (int i = 0; i < evictCount; i++) {
                nodes.Remove(used.Last!.Value.Key);
                used.RemoveLast();
            }
        }
        nodes[key] = used.AddFirst((key, value));
    }
}
