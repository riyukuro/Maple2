using Maple2.Database.Extensions;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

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

        // Those of the quests the owner has a row for.
        public HashSet<int> StoredQuests(long ownerId, IReadOnlyCollection<int> questIds) => Context.Quest.AsNoTracking()
            .Where(quest => quest.OwnerId == ownerId && questIds.Contains(quest.Id)).Select(quest => quest.Id).ToHashSet();

        // Deletes a quest's row and its accept reward grant, so that a later start is a first one. keepAcceptReward:
        // the grant stays, for an abandon or an expiry (the start after it gives no items again).
        public bool DeleteQuest(long ownerId, int questId, bool keepAcceptReward = false) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Model.Quest? quest = Context.Quest.Find(ownerId, questId);
            if (quest == null) {
                return false;
            }

            Context.Quest.Remove(quest);
            if (!keepAcceptReward && Context.QuestAcceptReward.Find(ownerId, questId) is { } grant) {
                Context.QuestAcceptReward.Remove(grant);
            }
            return SaveChanges();
        }

        // Deletes the rows the owner has of the quests; one never stored has none.
        public bool DeleteQuests(long ownerId, IReadOnlyCollection<int> questIds) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            Context.Quest.RemoveRange(Context.Quest.Where(quest => quest.OwnerId == ownerId && questIds.Contains(quest.Id)).ToList());
            return Context.TrySaveChanges();
        }

        // Deletes the owner's accept reward grants of the quests that match, for a restart of quests whose rows an
        // abandon already deleted.
        public bool DeleteQuestAcceptRewards(long ownerId, Func<int, bool> match) {
            Context.ChangeTracker.QueryTrackingBehavior = QueryTrackingBehavior.TrackAll;

            List<Model.QuestAcceptReward> grants = Context.QuestAcceptReward.Where(model => model.OwnerId == ownerId).ToList();
            Context.QuestAcceptReward.RemoveRange(grants.Where(grant => match(grant.QuestId)));
            return Context.TrySaveChanges();
        }

        public bool SaveQuests(long ownerId, ICollection<Quest> quests) {
            var models = new List<Model.Quest>(quests.Count);
            foreach (Quest quest in quests) {
                Model.Quest model = quest;
                model.OwnerId = ownerId;
                models.Add(model);
            }

            return Step(() => WriteQuests(ownerId, models));
        }

        // The quests a session's save left out, by owner: the session drops them once the save is stored.
        public HashSet<(long OwnerId, int QuestId)> GoneQuests { get; } = [];

        // In a session's save (LeaveOutGoneRows) a quest whose row is gone is left out and the others are stored: a new run
        // of an event drops the rows of its quests (BeginEventRun) while a session may hold them. Written again they would
        // be the old run's stamps.
        private bool WriteQuests(long ownerId, List<Model.Quest> models) {
            int failed = FailedSaves;
            Context.Quest.UpdateRange(models);
            if (Context.TrySaveChanges(out DbUpdateConcurrencyException? conflict)) {
                return true;
            }
            if (conflict == null) {
                return false;
            }
            if (!LeaveOutGoneRows) {
                Logger.LogError(conflict, "Quests of {OwnerId} not saved", ownerId);
                return false;
            }
            // For update: a transaction's plain read may still show a row deleted since the transaction began.
            HashSet<int> stored = Context.Database.IsRelational()
                ? Context.Database.SqlQueryRaw<int>("SELECT `Id` AS `Value` FROM `quest` WHERE `OwnerId` = {0} FOR UPDATE", ownerId).ToHashSet()
                : Context.Quest.AsNoTracking().Where(quest => quest.OwnerId == ownerId).Select(quest => quest.Id).ToHashSet();
            List<Model.Quest> gone = models.Where(quest => !stored.Contains(quest.Id)).ToList();
            if (gone.Count == 0) {
                Logger.LogError(conflict, "Quests of {OwnerId} not saved", ownerId);
                return false;
            }
            foreach (Model.Quest quest in gone) {
                Context.Entry(quest).State = EntityState.Detached;
                GoneQuests.Add((ownerId, quest.Id));
            }
            Logger.LogWarning("Quests {QuestIds} of {OwnerId}: their rows are gone, left out", string.Join(",", gone.Select(quest => quest.Id)), ownerId);
            if (Context.ChangeTracker.HasChanges() && !Context.TrySaveChanges()) {
                return false;
            }
            SaveMadeGood(failed);
            return true;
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
