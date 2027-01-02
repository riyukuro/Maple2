using Maple2.Database.Context;
using Maple2.Model.Metadata;
using System.Diagnostics.CodeAnalysis;

namespace Maple2.Database.Storage;

public class AiMetadataStorage(MetadataContext context) : MetadataStorage<string, AiMetadata>(context, CACHE_SIZE) {
    private const int CACHE_SIZE = 2500; // ~2.2k total items

    public bool TryGet(string name, [NotNullWhen(true)] out AiMetadata? npcAi) {
        if (Cache.TryGet(name, out npcAi)) {
            return true;
        }

        npcAi = ReadIfThere(name, context => {
            if (Cache.TryGet(name, out AiMetadata? held)) {
                return held;
            }

            AiMetadata? row = context.AiMetadata.Find(name);
            if (row != null) {
                Cache.AddReplace(name, row);
            }
            return row;
        });
        return npcAi != null;
    }

    public IEnumerable<AiMetadata> GetAis() {
        return Read(context => context.AiMetadata.ToList());
    }
}
