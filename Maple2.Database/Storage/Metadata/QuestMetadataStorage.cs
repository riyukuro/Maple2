using System.Diagnostics.CodeAnalysis;
using Maple2.Database.Context;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Database.Storage;

public class QuestMetadataStorage(MetadataContext context) : MetadataStorage<int, QuestMetadata>(context, CACHE_SIZE), ISearchable<QuestMetadata> {
    private const int CACHE_SIZE = 8000; // 4.903 quests are in the database with NA feature, 7.2k quests in xmls
    private volatile bool isInitialized;
    private Dictionary<int, int[]>? groups;

    public bool TryGet(int id, [NotNullWhen(true)] out QuestMetadata? quest) {
        if (Cache.TryGet(id, out quest)) {
            return true;
        }

        quest = ReadOnce(id, context => {
            if (Cache.TryGet(id, out QuestMetadata? held)) {
                return held;
            }

            QuestMetadata? row = context.QuestMetadata.Find(id);
            if (row != null) {
                Cache.AddReplace(id, row);
            }
            return row;
        });
        return quest != null;
    }

    public IEnumerable<QuestMetadata> GetQuests() {
        if (isInitialized) {
            return Cache.All().Values;
        }

        return ReadOnce("all", context => {
            if (isInitialized) {
                return Cache.All().Values;
            }

            List<QuestMetadata> allQuestsList = context.QuestMetadata.ToList();
            if (allQuestsList.Count > CACHE_SIZE) {
                // leaving this exception in case more quests are added in the future
                throw new Exception("Cache size exceeded the limit.");
            }

            List<QuestMetadata> held = allQuestsList.Select(quest => Cache.GetOrAdd(quest.Id, quest)).ToList();
            isInitialized = true;
            return (ICollection<QuestMetadata>) held;
        })!;
    }

    public override void InvalidateCache() {
        base.InvalidateCache();
        isInitialized = false;
        groups = null;
    }

    // require groupID: the ids of a group's quests the played client has, in id order, as the client's group list
    // (QuestDataTable m_390, built from its id-ordered quest map, questdata.cpp:2421; locked quests too).
    public IReadOnlyList<int> GetGroup(int groupId) {
        groups ??= Groups(GetQuests());
        return groups.TryGetValue(groupId, out int[]? ids) ? ids : [];
    }

    // The group lists of the stored quests. The ingest's feature filter already leaves out the quests of features the
    // client turns off (the client keeps a quest only when its feature is on, QuestDataTable::LoadQuestData,
    // questdata.cpp:1797), so the lists are the client's without a played client too (KR: the same 513 grouped
    // quests either way); with one, a quest it lacks (NotInPlayedClient) is left out as well.
    public static Dictionary<int, int[]> Groups(IEnumerable<QuestMetadata> quests) {
        return quests.Where(quest => quest.Require.GroupId != 0 && PlayedClientQuests.Known(quest.Basic))
            .GroupBy(quest => quest.Require.GroupId)
            .ToDictionary(group => group.Key, group => group.Select(quest => quest.Id).Order().ToArray());
    }

    public IEnumerable<QuestMetadata> GetQuestsByNpc(int npcId) {
        return GetQuests().Where(x => x.Basic.StartNpc == npcId).ToList();
    }

    public IEnumerable<QuestMetadata> GetQuestsByType(QuestType type) {
        return GetQuests().Where(x => x.Basic.Type == type);
    }

    public IEnumerable<QuestMetadata> GetQuestsByChapter(int chapterId) {
        return GetQuests().Where(x => x.Basic.ChapterId == chapterId);
    }

    public List<QuestMetadata> Search(string name) {
        return GetQuests().Where(x => x.Name != null && x.Name.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();
    }
}
