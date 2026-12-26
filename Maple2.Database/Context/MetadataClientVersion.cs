using System.Linq;
using Maple2.Database.Model.Metadata;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Database.Context;

// The client version (CLIENT_VERSION) the ingest filled the metadata database for: it reads some files in another way for the
// global client, and the data of one client is not the other's. Kept as a row of the checksum table, so the tables stay
// what they were. A filled database without the row is from before the setting, and so a Korean server's.
public static class MetadataClientVersion {
    private const string ROW = "CLIENT_VERSION";

    public static uint? Stored(DbContext context) =>
        context.Set<TableChecksum>().AsNoTracking().FirstOrDefault(row => row.TableName == ROW)?.Crc32C
        ?? (context.Set<TableChecksum>().Any() ? ClientVersion.KMS2 : null);

    // What a server is stopped with, as one line; null when the data is its client's. A Korean server on an empty database gets
    // the lines it always got.
    public static string? ServerProblem(DbContext context, uint version) {
        uint? stored = Stored(context);
        if (stored == version || (stored == null && version == ClientVersion.KMS2)) return null;
        return stored == null
            ? $"The metadata database is empty. Run Maple2.File.Ingest with CLIENT_VERSION={version}."
            : $"The metadata database (DATA_DB_NAME) was filled for client version {stored}, and CLIENT_VERSION is {version}. The server does not start: set CLIENT_VERSION to {stored}, or name another DATA_DB_NAME in .env and run Maple2.File.Ingest with CLIENT_VERSION={version}.";
    }

    // The same before an ingest, which would write one client's data over the other's.
    public static string? IngestProblem(DbContext context, uint version) {
        uint? stored = Stored(context);
        if (stored == null || stored == version) return null;
        return $"The metadata database (DATA_DB_NAME) was filled for client version {stored}, and CLIENT_VERSION is {version}. Nothing was changed: name another DATA_DB_NAME in .env, or run the ingest with --drop-data when no server uses that database any more.";
    }

    public static void Store(DbContext context, uint version) {
        TableChecksum? row = context.Set<TableChecksum>().Find(ROW);
        if (row?.Crc32C == version) return;
        if (row == null) {
            context.Add(new TableChecksum { TableName = ROW, Crc32C = version });
        } else {
            row.Crc32C = version;
        }
        context.SaveChanges();
    }
}
