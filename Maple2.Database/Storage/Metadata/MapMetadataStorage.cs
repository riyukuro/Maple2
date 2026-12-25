using System.Diagnostics.CodeAnalysis;
using Caching;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class MapMetadataStorage : MetadataStorage<int, MapMetadata>, ISearchable<MapMetadata> {
    private const int CACHE_SIZE = 2000; // ~1.3k total maps in the KMS data, ~1.6k in the GMS2 data
    private const int UGC_CACHE_SIZE = 200;

    protected readonly LRUCache<int, UgcMapMetadata> UgcCache;
    protected readonly Dictionary<string, ExportedUgcMapMetadata> ExportedUgcCache; // only 17 entries

    public MapMetadataStorage(MetadataContext context) : base(context, CACHE_SIZE) {
        UgcCache = new LRUCache<int, UgcMapMetadata>(UGC_CACHE_SIZE, (int) (UGC_CACHE_SIZE * 0.05));
        ExportedUgcCache = [];

        foreach (ExportedUgcMapMetadata exportedUgcMap in Read(context => context.ExportedUgcMapMetadata.ToList())) {
            ExportedUgcCache.Add(exportedUgcMap.Id, exportedUgcMap);
        }
    }

    public bool TryGet(int id, [NotNullWhen(true)] out MapMetadata? map) {
        if (Cache.TryGet(id, out map)) {
            return true;
        }

        map = ReadOnce(id, context => {
            if (Cache.TryGet(id, out MapMetadata? held)) {
                return held;
            }

            MapMetadata? row = context.MapMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return map != null;
    }

    // Every map's xblock, for the check at the start. The rows are not kept.
    public List<(int Id, string XBlock, bool NotInPlayedClient)> GetXBlocks() {
        return Read(context => context.MapMetadata.AsNoTracking().Select(map => new { map.Id, map.XBlock, map.Property }).ToList())
            .Select(map => (map.Id, map.XBlock, map.Property.NotInPlayedClient))
            .ToList();
    }

    public bool TryGetUgc(int id, [NotNullWhen(true)] out UgcMapMetadata? map) {
        if (UgcCache.TryGet(id, out map)) {
            return true;
        }

        map = ReadOnce(id, context => {
            if (UgcCache.TryGet(id, out UgcMapMetadata? held)) {
                return held;
            }

            UgcMapMetadata? row = context.UgcMapMetadata.Find(id);
            if (row != null) {
                UgcCache.AddReplace(id, row);
            }
            return row;
        });
        return map != null;
    }

    public IList<MapMetadata> GetMapsByType(Continent continent, MapType mapType) {
        return Read(context => context.MapMetadata.FromSqlRaw($"SELECT * FROM `map` WHERE JSON_EXTRACT(Property, '$.Type')={(int) mapType} AND JSON_EXTRACT(Property, '$.Continent')={(int) continent}")
            .ToList());
    }

    public IEnumerable<UgcMapMetadata> GetAllUgc() {
        foreach (UgcMapMetadata map in Read(context => context.UgcMapMetadata.ToList())) {
            yield return UgcCache.GetOrAdd(map.Id, map);
        }
    }

    public List<MapMetadata> Search(string name) {
        return Read(context => context.MapMetadata
            .Where(map => EF.Functions.Like(map.Name!, $"%{name}%"))
            .ToList());
    }

    public bool TryGetExportedUgc(string id, [NotNullWhen(true)] out ExportedUgcMapMetadata? map) {
        return ExportedUgcCache.TryGetValue(id, out map);
    }
}
