using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Context;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

public class ScriptMetadataStorage(MetadataContext context) : MetadataStorage<int, ScriptMetadata>(context, CACHE_SIZE) {
    private const int CACHE_SIZE = 7000; // ~6.5k total items

    public bool TryGet(int id, [NotNullWhen(true)] out ScriptMetadata? script) {
        if (Cache.TryGet(id, out script)) {
            return true;
        }

        script = ReadOnce(id, context => {
            if (Cache.TryGet(id, out ScriptMetadata? held)) {
                return held;
            }

            ScriptMetadata? row = context.ScriptMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return script != null;
    }
}
