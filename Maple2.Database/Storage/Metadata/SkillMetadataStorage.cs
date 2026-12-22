using System.Diagnostics.CodeAnalysis;
using Caching;
using Maple2.Database.Context;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class SkillMetadataStorage : MetadataStorage<(int, short), SkillMetadata>, ISearchable<StoredSkillMetadata> {
    private const int CACHE_SIZE = 23000; // ~22k total skill levels
    private const int EFFECT_CACHE_SIZE = 15000;  // ~14.5k total additional effect levels

    protected readonly LRUCache<(int Id, short Level), AdditionalEffectMetadata> EffectCache;

    public SkillMetadataStorage(MetadataContext context) : base(context, CACHE_SIZE) {
        EffectCache = new(EFFECT_CACHE_SIZE, (int) (EFFECT_CACHE_SIZE * 0.05));
    }

    public bool TryGet(int id, short level, [NotNullWhen(true)] out SkillMetadata? skill) {
        if (Cache.TryGet((id, level), out skill)) {
            return true;
        }

        skill = ReadOnce((id, level), context => {
            if (Cache.TryGet((id, level), out SkillMetadata? held)) {
                return held;
            }

            StoredSkillMetadata? storedSkill = context.SkillMetadata.Find(id);
            if (storedSkill == null) {
                return null;
            }

            SkillMetadata? row = null;
            foreach ((short dataLevel, SkillMetadataLevel data) in storedSkill.Levels) {
                var metadata = new SkillMetadata(id, dataLevel, storedSkill.Name, storedSkill.Property, storedSkill.State, data);
                Cache.AddReplace((id, dataLevel), metadata);

                if (dataLevel == level) {
                    row = metadata;
                }
            }
            return row;
        });
        return skill != null;
    }

    public bool TryGetEffect(int id, short level, [NotNullWhen(true)] out AdditionalEffectMetadata? effect) {
        if (EffectCache.TryGet((id, level), out effect)) {
            return true;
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
        return effect != null;
    }

    public List<StoredSkillMetadata> Search(string name) {
        return Read(context => context.SkillMetadata
            .Where(skill => EF.Functions.Like(skill.Name!, $"%{name}%"))
            .ToList());
    }
}
