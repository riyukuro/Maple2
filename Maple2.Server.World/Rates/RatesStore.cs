using Maple2.Database.Storage;

namespace Maple2.Server.World.Rates;

/// <summary>Where the rates are kept over a restart of the World (server-info).</summary>
public interface IRatesStore {
    string? Load();
    void Store(string? rates);
}

public sealed class RatesStore(GameStorage gameStorage) : IRatesStore {
    public string? Load() {
        using GameStorage.Request db = gameStorage.Context();
        return db.GetServerRates();
    }

    public void Store(string? rates) {
        using GameStorage.Request db = gameStorage.Context();
        db.StoreServerRates(rates);
    }
}
