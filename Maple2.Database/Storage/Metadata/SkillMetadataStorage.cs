using System.Diagnostics.CodeAnalysis;
using Caching;
using Maple2.Database.Context;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class SkillMetadataStorage : MetadataStorage<(int, short), SkillMetadata>, ISearchable<StoredSkillMetadata> {
    private const int CACHE_SIZE = 23000; // ~22k total skill levels
    private const int EFFECT_CACHE_SIZE = 15000;  // ~14.5k total additional effect levels

    // Skill and effect levels the data lacks. Skills of the data name some, so the same one is asked for at each hit; a
    // client's packet can ask for any, so the size is limited too.
    private const int MISSING_CACHE_SIZE = 4000;

    protected readonly LRUCache<(int Id, short Level), AdditionalEffectMetadata> EffectCache;
    private readonly LRUCache<(int Id, short Level), object> missingSkills = new(MISSING_CACHE_SIZE, MISSING_CACHE_SIZE / 20);
    private readonly LRUCache<(int Id, short Level), MissingEffect> missingEffects = new(MISSING_CACHE_SIZE, MISSING_CACHE_SIZE / 20);

    private sealed class MissingEffect {
        public int Noted;
    }

    public SkillMetadataStorage(MetadataContext context) : base(context, CACHE_SIZE) {
        EffectCache = new(EFFECT_CACHE_SIZE, (int) (EFFECT_CACHE_SIZE * 0.05));
    }

    public override void InvalidateCache() {
        base.InvalidateCache();
        EffectCache.Clear();
        missingSkills.Clear();
        missingEffects.Clear();
    }

    /// <summary>True the first time an effect level that <see cref="TryGetEffect"/> did not find is noted, so a hit that
    /// names it logs it once and not each time.</summary>
    public bool NoteMissingEffect(int id, short level) =>
        !missingEffects.TryGet((id, level), out MissingEffect? missing) || Interlocked.Exchange(ref missing.Noted, 1) == 0;

    public bool TryGet(int id, short level, [NotNullWhen(true)] out SkillMetadata? skill) {
        if (Cache.TryGet((id, level), out skill)) {
            return true;
        }
        if (missingSkills.TryGet((id, level), out _)) {
            return false;
        }

        // One row holds all levels, so those that ask for another level of the skill share the read.
        Dictionary<short, SkillMetadata>? levels = ReadOnce(id, context => {
            StoredSkillMetadata? row = context.SkillMetadata.Find(id);
            return row?.Levels.ToDictionary(entry => entry.Key, entry => Cache.GetOrAdd((id, entry.Key),
                new SkillMetadata(id, entry.Key, row.Name, row.Property, row.State, entry.Value)));
        });
        if (levels != null && levels.TryGetValue(level, out skill)) {
            return true;
        }
        missingSkills.AddReplace((id, level), this);
        return false;
    }

    public bool TryGetEffect(int id, short level, [NotNullWhen(true)] out AdditionalEffectMetadata? effect) {
        if (EffectCache.TryGet((id, level), out effect)) {
            return true;
        }
        if (missingEffects.TryGet((id, level), out _)) {
            return false;
        }

        effect = ReadOnce((id, level), context => {
            if (EffectCache.TryGet((id, level), out AdditionalEffectMetadata? held)) {
                return held;
            }

            AdditionalEffectMetadata? row = context.AdditionalEffectMetadata.Find(id, level);
            if (row != null) {
                EffectCache.AddReplace((id, level), row);
            }
            return row;
        });
        if (effect == null) {
            missingEffects.GetOrAdd((id, level), new MissingEffect());
        }
        return effect != null;
    }

    public List<StoredSkillMetadata> Search(string name) {
        return Read(context => context.SkillMetadata
            .Where(skill => EF.Functions.Like(skill.Name!, $"%{name}%"))
            .ToList());
    }
}
