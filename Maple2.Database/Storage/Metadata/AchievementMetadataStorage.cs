using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public class AchievementMetadataStorage(MetadataContext context) : MetadataStorage<int, AchievementMetadata>(context, CACHE_SIZE), ISearchable<AchievementMetadata> {
    private const int CACHE_SIZE = 2500; // ~2.2k total trophies

    // The trophies of each condition type, in id order. Nearly every action of a player asks for some type.
    private volatile Dictionary<ConditionType, AchievementMetadata[]>? byType;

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
        return (byType ?? Load()).TryGetValue(type, out AchievementMetadata[]? achievements) ? achievements : [];
    }

    // Reads all trophies once and lists them by condition type. The server does this when it starts; else the first
    // GetType does it, on the thread of the field or the session that asks.
    public Dictionary<ConditionType, AchievementMetadata[]> Load() {
        return ReadOnce("all", context => {
            if (byType is { } loaded) {
                return loaded;
            }

            return byType = ByType(context.AchievementMetadata.OrderBy(achievement => achievement.Id).ToList()
                .Select(achievement => Cache.GetOrAdd(achievement.Id, achievement)));
        })!;
    }

    // A trophy whose grades ask for several condition types is listed under each of them.
    public static Dictionary<ConditionType, AchievementMetadata[]> ByType(IEnumerable<AchievementMetadata> achievements) {
        return achievements
            .SelectMany(achievement => achievement.Grades.Values.Select(grade => grade.Condition.Type).Distinct(), (achievement, type) => (type, achievement))
            .GroupBy(entry => entry.type, entry => entry.achievement)
            .ToDictionary(group => group.Key, group => group.ToArray());
    }

    public override void InvalidateCache() {
        base.InvalidateCache();
        byType = null;
    }

    // All trophies with a grade, in id order.
    public ICollection<AchievementMetadata> GetAll() {
        return (byType ?? Load()).Values.SelectMany(achievements => achievements)
            .DistinctBy(achievement => achievement.Id)
            .OrderBy(achievement => achievement.Id)
            .ToList();
    }

    public List<AchievementMetadata> Search(string name) {
        return Read(context => context.AchievementMetadata
            .Where(achievement => EF.Functions.Like(achievement.Name!, $"%{name}%"))
            .ToList());
    }
}
