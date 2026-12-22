using Maple2.Database.Extensions;
using Maple2.Model.Game.Dungeon;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Storage;

public partial class GameStorage {
    public partial class Request {
        public Dictionary<int, DungeonRecord> GetDungeonRecords(long ownerId) {
            return Context.DungeonRecord.Where(record => record.OwnerId == ownerId)
                .AsEnumerable()
                .Select<Model.DungeonRecord, DungeonRecord>(record => record)
                .ToDictionary(record => record.DungeonId);
        }

        public DungeonRecord? CreateDungeonRecord(DungeonRecord dungeonRecord, long ownerId) {
            Model.DungeonRecord model = dungeonRecord;
            model.OwnerId = ownerId;
            Context.DungeonRecord.Add(model);

            return Context.TrySaveChanges() ? model : null;
        }

        public bool SaveDungeonRecords(long ownerId, params DungeonRecord[] records) {
            var models = new Model.DungeonRecord[records.Length];
            for (int i = 0; i < records.Length; i++) {
                models[i] = records[i];
                models[i].OwnerId = ownerId;
                Context.DungeonRecord.Update(models[i]);
            }

            return Context.TrySaveChanges();
        }

        // The account reward rooms' counts of the account (dungeon-account-record), by room.
        public Dictionary<int, DungeonRecord> GetDungeonAccountRecords(long accountId) {
            return Context.DungeonAccountRecord.AsNoTracking()
                .Where(record => record.AccountId == accountId)
                .AsEnumerable()
                .ToDictionary(record => record.DungeonId, record => {
                    var result = new DungeonRecord(record.DungeonId);
                    record.CopyTo(result);
                    return result;
                });
        }

        // The rows of a room that the account's characters keep (dungeon-record), which an account count is first
        // made from.
        public List<DungeonRecord> GetAccountCharacterDungeonRecords(long accountId, int dungeonId) {
            return Context.DungeonRecord
                .Where(record => record.DungeonId == dungeonId
                                 && Context.Character.Any(character => character.Id == record.OwnerId && character.AccountId == accountId))
                .AsEnumerable()
                .Select<Model.DungeonRecord, DungeonRecord>(record => record)
                .ToList();
        }

        public bool CreateDungeonAccountRecord(long accountId, DungeonRecord record) {
            Model.DungeonAccountRecord model = Model.DungeonAccountRecord.From(accountId, record);
            Context.DungeonAccountRecord.Add(model);
            if (Context.TrySaveChanges()) {
                return true;
            }
            // A failed row leaves the context, so the next rooms' saves do not try it again.
            Context.Entry(model).State = EntityState.Detached;
            return false;
        }

        // The counts of the given account rooms' records, with the character's rows.
        public bool SaveDungeonRecords(long accountId, long ownerId, IReadOnlySet<int> accountRooms, params DungeonRecord[] records) {
            var models = new List<Model.DungeonRecord>(records.Length);
            var accountModels = new List<Model.DungeonAccountRecord>();
            foreach (DungeonRecord record in records) {
                Model.DungeonRecord model = record;
                model.OwnerId = ownerId;
                models.Add(model);
                if (accountRooms.Contains(record.DungeonId)) {
                    accountModels.Add(Model.DungeonAccountRecord.From(accountId, record));
                }
            }

            return Step(() => {
                Context.DungeonRecord.UpdateRange(models);
                Context.DungeonAccountRecord.UpdateRange(accountModels);
                return Context.TrySaveChanges();
            });
        }
    }
}
