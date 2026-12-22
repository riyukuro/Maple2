using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public Quest? CreateQuest(long ownerId, Quest quest) {
            Model.Quest model = quest;
            model.OwnerId = ownerId;
            Context.Quest.Add(model);

            return Context.TrySaveChanges() ? ToQuest(model) : null;
        }

        public IDictionary<int, Quest> GetQuests(long ownerId) {
            return Context.Quest.Where(quest => quest.OwnerId == ownerId)
                .AsEnumerable()
                .Select(ToQuest)
                .Where(quest => quest != null)
                .ToDictionary(quest => quest!.Id, quest => quest!);
        }

        public bool DeleteQuest(long ownerId, int questId) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Quest? quest = Context.Quest.Find(ownerId, questId);
            if (quest == null) {
                return false;
            }

            Context.Quest.Remove(quest);
            return SaveChanges();
        }

        public bool SaveQuests(long ownerId, ICollection<Quest> quests) {
            foreach (Quest quest in quests) {
                Model.Quest model = quest;
                model.OwnerId = ownerId;

                Context.Quest.Update(model);
            }

            return Context.TrySaveChanges();
        }

        // The stored accept reward grant of a quest (see Model.QuestAcceptReward): the completion count and the time of
        // the start that gave the items, or null when none gave them.
        public (int CompletionCount, long GrantTime)? GetQuestAcceptReward(long ownerId, int questId) {
            Model.QuestAcceptReward? grant = Context.QuestAcceptReward.AsNoTracking()
                .FirstOrDefault(model => model.OwnerId == ownerId && model.QuestId == questId);
            return grant == null ? null : (grant.CompletionCount, grant.GrantTime);
        }

        // Marks the accept reward of a quest given, stored with the request's next save (the quest's own row, so the
        // two are stored together or not at all).
        public void StageQuestAcceptReward(long ownerId, int questId, int completionCount, long grantTime) {
            Model.QuestAcceptReward? grant = Context.QuestAcceptReward.Find(ownerId, questId);
            if (grant == null) {
                Context.QuestAcceptReward.Add(new Model.QuestAcceptReward {
                    OwnerId = ownerId,
                    QuestId = questId,
                    CompletionCount = completionCount,
                    GrantTime = grantTime,
                });
                return;
            }
            grant.CompletionCount = completionCount;
            grant.GrantTime = grantTime;
            Context.QuestAcceptReward.Update(grant);
        }

        // Converts model to quest if possible, otherwise returns null.
        private Quest? ToQuest(Model.Quest? model) {
            if (model == null) {
                return null;
            }

            return game.questMetadata.TryGet(model.Id, out QuestMetadata? metadata) ? model.Convert(metadata) : null;
        }
    }
}
