using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Context;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

public class RideMetadataStorage(MetadataContext context) : MetadataStorage<int, RideMetadata>(context, CACHE_SIZE) {
    private const int CACHE_SIZE = 800; // ~610 total mounts

    public bool TryGet(int id, [NotNullWhen(true)] out RideMetadata? ride) {
        if (Cache.TryGet(id, out ride)) {
            return true;
        }

        ride = ReadOnce(id, context => {
            if (Cache.TryGet(id, out RideMetadata? held)) {
                return held;
            }

            RideMetadata? row = context.RideMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return ride != null;
    }
}
