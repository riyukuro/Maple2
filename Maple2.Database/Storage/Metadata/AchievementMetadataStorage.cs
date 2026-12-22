using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class AchievementMetadataStorage(MetadataContext context) : MetadataStorage<int, AchievementMetadata>(context, CACHE_SIZE), ISearchable<AchievementMetadata> {
    private const int CACHE_SIZE = 2500; // ~2.2k total trophies

    private readonly HashSet<ConditionType> cachedTypes = [];

    public bool TryGet(int id, [NotNullWhen(true)] out AchievementMetadata? achievement) {
        if (Cache.TryGet(id, out achievement)) {
            return true;
        }

        achievement = ReadOnce(id, context => {
            if (Cache.TryGet(id, out AchievementMetadata? held)) {
                return held;
            }

            AchievementMetadata? row = context.AchievementMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return achievement != null;
    }

    public ICollection<AchievementMetadata> GetType(ConditionType type) {
        lock (Context) {
            // If we've already loaded this type, use cached items
            if (cachedTypes.Contains(type)) {
                return Cache.All().Values
                    .Where(achievement => achievement.Grades.Values.Any(grade => grade.Condition.Type == type))
                    .ToList();
            }

            // Otherwise, query from database and cache all results
            List<AchievementMetadata> achievements = Context.AchievementMetadata
                .AsEnumerable()
                .Where(achievement => achievement.Grades.Values.Any(grade => grade.Condition.Type == type))
                .ToList();

            foreach (AchievementMetadata achievement in achievements) {
                Cache.AddReplace(achievement.Id, achievement);
            }

            cachedTypes.Add(type);

            return achievements;
        }
    }

    public ICollection<AchievementMetadata> GetAll() {
        return Read(context => context.AchievementMetadata.ToList());
    }

    public List<AchievementMetadata> Search(string name) {
        return Read(context => context.AchievementMetadata
            .Where(achievement => EF.Functions.Like(achievement.Name!, $"%{name}%"))
            .ToList());
    }
}
