using Maple2.Database.Extensions;
using Maple2.Model.Game.Dungeon;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.Logging;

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

        // The counts of the given account rooms' records, with the character's rows. A character has a row for every
        // room and a save comes with each logout, while hardly any of them changed: only rows that differ from the
        // stored ones are written. The stored ones are read locked, as the writes of all of them would lock them: a
        // store given up after its commit was sent, or a reset, is waited for and its rows are compared, not older ones.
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
                (List<Model.DungeonRecord> changed, List<Model.DungeonAccountRecord> accountChanged) = (models, accountModels);
                // A lock lasts as long as its transaction: without one the rows could change before the write.
                if (!Context.Database.IsRelational() || Context.Database.CurrentTransaction != null) {
                    try {
                        changed = Changed(models, StoredDungeonRecords(ownerId), model => model.DungeonId);
                        accountChanged = Changed(accountModels, StoredDungeonAccountRecords(accountId, accountModels.Count), model => model.DungeonId);
                    } catch (Exception ex) {
                        Logger.LogError(ex, "Failed to read the dungeon records of character {CharacterId}", ownerId);
                        return false;
                    }
                }
                Context.DungeonRecord.UpdateRange(changed);
                Context.DungeonAccountRecord.UpdateRange(accountChanged);
                return Context.TrySaveChanges();
            });
        }

        private List<Model.DungeonRecord> StoredDungeonRecords(long ownerId) {
            IQueryable<Model.DungeonRecord> rows = Context.Database.IsRelational()
                ? Context.DungeonRecord.FromSqlRaw("SELECT * FROM `dungeon-record` WHERE `OwnerId` = {0} FOR UPDATE", ownerId)
                : Context.DungeonRecord.Where(row => row.OwnerId == ownerId);
            return rows.AsNoTracking().ToList();
        }

        private List<Model.DungeonAccountRecord> StoredDungeonAccountRecords(long accountId, int wanted) {
            if (wanted == 0) {
                return [];
            }
            IQueryable<Model.DungeonAccountRecord> rows = Context.Database.IsRelational()
                ? Context.DungeonAccountRecord.FromSqlRaw("SELECT * FROM `dungeon-account-record` WHERE `AccountId` = {0} FOR UPDATE", accountId)
                : Context.DungeonAccountRecord.Where(row => row.AccountId == accountId);
            return rows.AsNoTracking().ToList();
        }

        // Without the rows that are stored as they are. A row that is not stored stays in: its write fails, as before.
        private List<T> Changed<T>(List<T> models, List<T> stored, Func<T, int> room) where T : class {
            Dictionary<int, T> rows = stored.ToDictionary(room);
            IProperty[] columns = Context.Model.FindEntityType(typeof(T))!.GetProperties().ToArray();
            return models.Where(model => !rows.TryGetValue(room(model), out T? row)
                                         || columns.Any(column => !Equals(column.PropertyInfo!.GetValue(model), column.PropertyInfo.GetValue(row)))).ToList();
        }
    }
}
