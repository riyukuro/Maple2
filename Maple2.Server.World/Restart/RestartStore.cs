using Maple2.Database.Storage;

namespace Maple2.Server.World.Restart;

public sealed class RestartStore(GameStorage gameStorage) : IRestartStore {
    public IEnumerable<(string Key, DateTime Expiry)> Load() {
        using GameStorage.Request db = gameStorage.Context();
        return db.GetReturnPlans();
    }

    public void Store(string key, DateTime expiry) {
        using GameStorage.Request db = gameStorage.Context();
        db.StoreReturnPlan(key, expiry);
    }

    public void Delete(string key) {
        using GameStorage.Request db = gameStorage.Context();
        db.DeleteReturnPlan(key);
    }
}
