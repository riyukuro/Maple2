using System;
using System.Linq;
using Maple2.Database.Model;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Context;

// The client version (CLIENT_VERSION) the game database belongs to. What the server stores for one client (items, stats,
// skins, quests) is not there or is something else for the other, so a server of the other version does not start on it.
// The World writes it at its first start, as a key of server-info; a database that was used and has no such key is from
// before the setting, and so the Korean client's. Used: it has an account, or another row of server-info, which the World
// makes at its first start.
public static class StoredClientVersion {
    private const string KEY = "ClientVersion-";

    // What is wrong, as one line; null when nothing is. `store`: the World's start, which writes a missing version. A Korean
    // server starts without it as it always did (`notStored` is told): without the key the database is its own anyway.
    public static string? Problem(Ms2Context context, uint version, bool store = false, Action<Exception>? notStored = null) {
        string? key = context.ServerInfo.AsNoTracking().Where(row => row.Key.StartsWith(KEY)).Select(row => row.Key).FirstOrDefault();
        string? stored = key?[KEY.Length..] ?? (context.Account.Any() || context.ServerInfo.Any() ? ClientVersion.KMS2.ToString() : null);
        if (stored != null && stored != version.ToString()) {
            return $"The game database belongs to a server for client version {stored}, and CLIENT_VERSION is {version}. The server does not start: set CLIENT_VERSION to {stored}, or give this server databases of its own (GAME_DB_NAME and DATA_DB_NAME in .env).";
        }
        if (store && key == null) {
            context.ServerInfo.Add(new ServerInfo { Key = KEY + version, LastModified = DateTime.Now });
            try {
                context.SaveChanges();
            } catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException) {
                context.ChangeTracker.Clear();
                if (version != ClientVersion.KMS2) {
                    return $"The client version could not be written into the game database ({ex.GetBaseException().Message}). The server does not start: without it the database would count as a Korean server's.";
                }
                notStored?.Invoke(ex);
            }
        }
        return null;
    }
}
