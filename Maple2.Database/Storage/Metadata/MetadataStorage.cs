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

    // Reads with a context of its own: no read waits for another one, whatever the storage. The storages of a server
    // share Context, so a lock on it made every field and session wait for the slowest read.
    protected T Read<T>(Func<MetadataContext, T> read) {
        using MetadataContext context = Context.Open();
        return read(context);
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

    public virtual void InvalidateCache() {
        Cache.Clear();
    }
}

public interface ISearchable<T> where T : ISearchResult {
    public List<T> Search(string name);
}
