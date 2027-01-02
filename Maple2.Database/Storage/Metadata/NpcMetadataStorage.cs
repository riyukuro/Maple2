using System.Diagnostics.CodeAnalysis;
using Caching;
using Maple2.Database.Context;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class NpcMetadataStorage : MetadataStorage<int, NpcMetadata>, ISearchable<NpcMetadata> {
    private const int CACHE_SIZE = 12000; // ~8.6k total npcs in the KMS data, ~10.2k in the GMS2 data
    private const int ANI_CACHE_SIZE = 2500;
    private const int MOB_BASE_ID = 20000000; // Starting id for mobs

    private readonly Dictionary<string, HashSet<int>> tagLookup;
    // The mobs of each sub tag: a region spawn also picks an npc by its sub tags (RegionSpawnRules).
    private readonly Dictionary<string, HashSet<int>> subTagLookup;
    protected readonly LRUCache<string, AnimationMetadata> AniCache;

    public NpcMetadataStorage(MetadataContext context) : base(context, CACHE_SIZE) {
        tagLookup = new Dictionary<string, HashSet<int>>();
        subTagLookup = new Dictionary<string, HashSet<int>>();
        AniCache = new LRUCache<string, AnimationMetadata>(ANI_CACHE_SIZE, (int) (ANI_CACHE_SIZE * 0.05));

        foreach (NpcMetadata npc in Read(context => context.NpcMetadata.Where(npc => npc.Id > MOB_BASE_ID).ToList())) {
            Cache.AddReplace(npc.Id, npc);
            foreach (string tag in npc.Basic.MainTags) {
                if (!tagLookup.ContainsKey(tag)) {
                    tagLookup[tag] = [];
                }

                tagLookup[tag].Add(npc.Id);
            }
            foreach (string tag in npc.Basic.SubTags) {
                if (!subTagLookup.ContainsKey(tag)) {
                    subTagLookup[tag] = [];
                }

                subTagLookup[tag].Add(npc.Id);
            }
        }
    }

    public override void InvalidateCache() {
        base.InvalidateCache();
        AniCache.Clear();
    }

    public bool TryGet(int id, [NotNullWhen(true)] out NpcMetadata? npc) {
        if (Cache.TryGet(id, out npc)) {
            return true;
        }

        npc = ReadIfThere(id, context => {
            if (Cache.TryGet(id, out NpcMetadata? held)) {
                return held;
            }

            NpcMetadata? row = context.NpcMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return npc != null;
    }

    public bool TryLookupTag(string tag, [NotNullWhen(true)] out IReadOnlyCollection<int>? npcIds) {
        bool result = tagLookup.TryGetValue(tag, out HashSet<int>? set);
        npcIds = set;

        return result;
    }

    public bool TryLookupSubTag(string tag, [NotNullWhen(true)] out IReadOnlyCollection<int>? npcIds) {
        bool result = subTagLookup.TryGetValue(tag, out HashSet<int>? set);
        npcIds = set;

        return result;
    }

    public List<NpcMetadata> Search(string name) {
        return Read(context => context.NpcMetadata
            .Where(npc => EF.Functions.Like(npc.Name!, $"%{name}%"))
            .ToList());
    }

    public AnimationMetadata? GetAnimation(string model) {
        if (AniCache.TryGet(model, out AnimationMetadata? animation)) {
            return animation;
        }

        return ReadIfThere(model, context => {
            if (AniCache.TryGet(model, out AnimationMetadata? held)) {
                return held;
            }

            AnimationMetadata? row = context.AnimationMetadata.Find(model);
            if (row != null) {
                row = row with { Sequences = AnimationMetadata.IgnoreCase(row.Sequences) };
                AniCache.AddReplace(model, row);
            }
            return row;
        });
    }
}
