using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Extensions;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Maple2.Database.Model;

internal class Quest {
    public long OwnerId { get; set; }
    public int Id { get; set; }
    public QuestState State { get; set; }
    public int CompletionCount { get; set; }
    public long StartTime { get; set; }
    public long EndTime { get; set; }
    public long LastStartTime { get; set; }
    public long LastEndTime { get; set; }
    public bool Track { get; set; }
    public SortedDictionary<int, QuestCondition> Conditions { get; set; } = [];

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator Quest?(Maple2.Model.Game.Quest? other) {
        if (other == null) {
            return null;
        }
        var quest = new Quest {
            Id = other.Id,
            State = other.State,
            CompletionCount = other.CompletionCount,
            StartTime = other.StartTime,
            EndTime = other.EndTime,
            LastStartTime = other.LastStartTime,
            LastEndTime = other.LastEndTime,
            Track = other.Track,
            Conditions = new SortedDictionary<int, QuestCondition>(),
        };

        foreach ((int index, Maple2.Model.Game.Quest.Condition condition) in other.Conditions) {
            QuestCondition stored = condition;
            // Only a quest under way needs its conditions found again; a completed one counts no more.
            if (other.State == QuestState.Started) {
                stored.Key = QuestCondition.KeyOf(condition.Metadata);
            }
            quest.Conditions.Add(index, stored);
        }

        return quest;
    }

    // Use explicit Convert() here because we need metadata to construct Quest.
    public Maple2.Model.Game.Quest Convert(QuestMetadata metadata) {
        var quest = new Maple2.Model.Game.Quest(metadata) {
            State = State,
            CompletionCount = CompletionCount,
            StartTime = StartTime,
            EndTime = EndTime,
            LastStartTime = LastStartTime,
            LastEndTime = LastEndTime,
            Track = Track,
        };

        // The quest's conditions as its data has them now, each with its stored counter: a condition added to the data since
        // starts at 0, and one no longer in it is left out.
        QuestCondition?[] found = FindConditions(metadata.Conditions);
        for (int i = 0; i < metadata.Conditions.Length; i++) {
            quest.Conditions.Add(i, found[i]?.Convert(metadata.Conditions[i]) ?? new Maple2.Model.Game.Quest.Condition(metadata.Conditions[i]));
        }

        return quest;
    }

    // The stored counter of each condition of the data, null for one that has none. A condition is found by its key, so
    // one added or removed before it does not give it another's counter. What is left goes by its place: a row stored
    // without keys, and a condition whose codes the data changed (its type stays the same).
    private QuestCondition?[] FindConditions(ConditionMetadata[] conditions) {
        var found = new QuestCondition?[conditions.Length];
        var left = new SortedDictionary<int, QuestCondition>(Conditions);
        if (left.Values.Any(stored => stored.Key != null)) {
            for (int i = 0; i < conditions.Length; i++) {
                string key = QuestCondition.KeyOf(conditions[i]);
                foreach ((int index, QuestCondition stored) in left) {
                    if (stored.Key == key) {
                        found[i] = stored;
                        left.Remove(index);
                        break;
                    }
                }
            }
        }
        for (int i = 0; i < conditions.Length; i++) {
            if (found[i] == null && left.TryGetValue(i, out QuestCondition? stored) && stored.MayBe(conditions[i])) {
                found[i] = stored;
            }
        }
        return found;
    }

    public static void Configure(EntityTypeBuilder<Quest> builder) {
        builder.ToTable("quest");
        builder.HasKey(quest => new { quest.OwnerId, quest.Id });
        builder.Property(quest => quest.Conditions).HasJsonConversion().IsRequired();
    }
}

internal class QuestCondition {
    public int Counter { get; set; }
    // What the condition asks for (KeyOf), null (and not in the JSON) in a row stored before it was kept.
    public string? Key { get; set; }

    // The condition's type and a hash of its codes, target and party counts. Not its value: a condition whose needed count
    // changed keeps what was counted. The hash is FNV-1a, which is the same in every run (string.GetHashCode is not).
    public static string KeyOf(ConditionMetadata metadata) {
        ulong hash = 14695981039346656037;
        void Add(long value) {
            for (int i = 0; i < sizeof(long); i++) {
                // unchecked: the Debug build checks overflow, and this hash wraps on purpose.
                hash = unchecked((hash ^ (byte) (value >> (i * 8))) * 1099511628211);
            }
        }
        // Each list by its length first, so that no two lists run into one another.
        void AddParameters(ConditionMetadata.Parameters? parameters) {
            Add(parameters?.Strings?.Length ?? -1);
            foreach (string text in parameters?.Strings ?? []) {
                Add(text.Length);
                foreach (char letter in text) {
                    Add(letter);
                }
            }
            Add(parameters?.Range == null ? 0 : 1);
            Add(parameters?.Range?.Min ?? 0);
            Add(parameters?.Range?.Max ?? 0);
            Add(parameters?.Integers?.Length ?? -1);
            foreach (int value in parameters?.Integers ?? []) {
                Add(value);
            }
            Add(parameters?.Ranges?.Length ?? -1);
            foreach (ConditionMetadata.Range<int> range in parameters?.Ranges ?? []) {
                Add(range.Min);
                Add(range.Max);
            }
        }

        AddParameters(metadata.Codes);
        AddParameters(metadata.Target);
        Add(metadata.PartyCount);
        Add(metadata.GuildPartyCount);
        return $"{TypePart(metadata)}{hash:x16}";
    }

    private static string TypePart(ConditionMetadata metadata) => $"{metadata.Type}:";

    // Whether a condition at the same place can be this one: any for a row without a key, else one of the same type.
    public bool MayBe(ConditionMetadata metadata) => Key == null || Key.StartsWith(TypePart(metadata), StringComparison.Ordinal);

    [return: NotNullIfNotNull(nameof(other))]
    public static implicit operator QuestCondition?(Maple2.Model.Game.Quest.Condition? other) {
        return other == null ? null : new QuestCondition {
            Counter = other.Counter,
        };
    }

    // Use explicit Convert() here because we need metadata to construct Quest.
    public Maple2.Model.Game.Quest.Condition Convert(ConditionMetadata metadata) {
        return new Maple2.Model.Game.Quest.Condition(metadata) {
            Counter = Counter,
        };
    }
}
