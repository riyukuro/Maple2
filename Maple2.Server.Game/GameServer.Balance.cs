using Maple2.Database.Storage;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game;

public partial class GameServer {
    private static readonly object BalanceMutex = new();

    /// <summary>Reads the balance tables (BalanceRows) again. From then on the server counts with them, and every client that
    /// takes them from this server (the extension BalanceTables) is told at once. All or nothing: what is wrong with them
    /// otherwise, and the server goes on with the ones it has.</summary>
    public string? ReloadBalance(TableMetadataStorage tables, ServerTableMetadataStorage serverTables) {
        lock (BalanceMutex) {
            BalanceRows rows;
            BalanceTables set;
            try {
                rows = BalanceRows.Read(tables, serverTables);
                // Also finds a row without one of its parts.
                set = BalanceTables.Of(rows);
            } catch (Exception ex) {
                Logger.Warning(ex, "The balance tables do not read; the old ones stay");
                return ex.Message;
            }

            byte[]? before = BalanceTables.Of(tables, serverTables)?.Hash;
            rows.Use(tables, serverTables);
            BalanceTables.Use(tables, set);
            int told = 0;
            foreach (GameSession session in GetSessions()) {
                if (session.BalanceChanged()) {
                    told++;
                }
            }
            Logger.Information("Balance tables read again: {Before} -> {After}, {Told} clients told", Name(before), Name(set.Hash), told);
            return null;
        }
    }

    private static string Name(byte[]? hash) => hash == null ? "none" : Convert.ToHexString(hash, 0, 6);
}
