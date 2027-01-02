using System.Collections.Concurrent;
using Caching;
using Maple2.Database.Context;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

public abstract class MetadataStorage<TK, TV> where TK : notnull {
    protected readonly MetadataContext Context;
    protected readonly LRUCache<TK, TV> Cache;

    protected MetadataStorage(MetadataContext context, int capacity) {
        Context = context;
        Cache = new LRUCache<TK, TV>(capacity, (int) (capacity * 0.05));
    }

    // The reads that run now, one for each kind of row and key.
    private ConcurrentDictionary<(Type, object), Lazy<object?>>? running;

    // The rows asked for that the data lacks. Rows name some of them (an npc names an AI file that does not ship), so the
    // same one is asked for at each spawn; the size is limited, for a client's packet can name any.
    private const int MISSING_CACHE_SIZE = 4000;
    private LRUCache<(Type, object), object>? missing;

    private LRUCache<(Type, object), object> Missing => LazyInitializer.EnsureInitialized(ref missing,
        () => new LRUCache<(Type, object), object>(MISSING_CACHE_SIZE, MISSING_CACHE_SIZE / 20));

    // Reads with a context of its own: a slow read does not hold up another one, whatever the storage. The storages of a
    // server share Context, so a lock on it made every field and session wait for the slowest read.
    protected T Read<T>(Func<MetadataContext, T> read) {
        return Context.Read(read);
    }

    // One read for all that ask for the same key at the same time. read looks in the cache first (the row may have
    // come in since the caller looked) and puts what it finds there.
    protected T? ReadOnce<T>(object key, Func<MetadataContext, T?> read) where T : class {
        ConcurrentDictionary<(Type, object), Lazy<object?>> reads = LazyInitializer.EnsureInitialized(ref running,
            () => new ConcurrentDictionary<(Type, object), Lazy<object?>>());
        Lazy<object?> entry = reads.GetOrAdd((typeof(T), key), _ => new Lazy<object?>(() => Read(read)));
        try {
            return (T?) entry.Value;
        } finally {
            // A failed read is not kept either: the next caller reads again.
            reads.TryRemove(new KeyValuePair<(Type, object), Lazy<object?>>((typeof(T), key), entry));
        }
    }

    // ReadOnce that asks the database once only for a row it lacks. A failed read says nothing about the row.
    protected T? ReadIfThere<T>(object key, Func<MetadataContext, T?> read) where T : class {
        if (Missing.TryGet((typeof(T), key), out _)) {
            return null;
        }

        T? row = ReadOnce(key, read);
        if (row == null) {
            Missing.AddReplace((typeof(T), key), this);
        }
        return row;
    }

    public virtual void InvalidateCache() {
        Cache.Clear();
        Missing.Clear();
    }
}

public interface ISearchable<T> where T : ISearchResult {
    public List<T> Search(string name);
}
