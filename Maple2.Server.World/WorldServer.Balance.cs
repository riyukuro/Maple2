using Maple2.Database.Storage;

namespace Maple2.Server.World;

// The balance tables (BalanceRows) read again while the server runs. The caller has checked that the requester may.
public partial class WorldServer {
    // One after the other: the channels and the World end with the same rows.
    private static readonly object BalanceMutex = new();

    private TableMetadataStorage? tableMetadata;

    public void UseTables(TableMetadataStorage tables) => tableMetadata = tables;

    // Rows that do not read are refused here, before any channel is asked. A channel that refuses or does not answer goes on
    // with the rows it has; the answer names it.
    public AdminResponse ReloadBalance(long requester) {
        if (tableMetadata == null) {
            return new AdminResponse { Error = 1, Message = "The tables are not ready." };
        }
        lock (BalanceMutex) {
            BalanceRows rows;
            try {
                rows = BalanceRows.Read(tableMetadata, serverTableMetadata);
            } catch (Exception ex) {
                logger.Warning(ex, "Balance tables not read again for {Requester}", requester);
                return new AdminResponse { Error = 1, Message = $"The tables do not read, nothing is changed: {ex.Message}" };
            }

            int asked = 0, took = 0;
            string failed = string.Empty;
            foreach ((int channel, AdminResponse? answer, Exception? error) in
                     channelClients.AskAll((_, client) => client.Admin(new AdminRequest { BalanceReload = new AdminRequest.Types.BalanceReload() }))) {
                asked++;
                if (error == null && answer is { Error: 0 }) {
                    took++;
                    continue;
                }
                logger.Error(error, "Channel {Channel} did not take the balance tables: {Answer}", channel, answer?.Message);
                failed += $"Channel {channel} goes on with the old tables: {answer?.Message ?? "no answer"}\n";
            }
            if (asked > 0 && took == 0) {
                logger.Information("Balance tables not changed for {Requester}: no channel took them", requester);
                return new AdminResponse { Error = 1, Message = failed };
            }
            rows.Use(tableMetadata, serverTableMetadata);
            logger.Information("Balance tables read again by {Requester}: {Took} of {Asked} channels", requester, took, asked);
            return new AdminResponse { Message = failed };
        }
    }
}
