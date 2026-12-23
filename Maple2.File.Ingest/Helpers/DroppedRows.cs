namespace Maple2.File.Ingest.Helpers;

// The one line the ingest writes for the rows or values of a table it could not take: how many, why, and the first of them.
public static class DroppedRows {
    private const int Named = 10;

    public static void Log(string table, string what, IReadOnlyCollection<string> rows) {
        if (rows.Count == 0) {
            return;
        }
        string more = rows.Count > Named ? ", ..." : "";
        Console.WriteLine($"{table}: {rows.Count} {what} ({string.Join(", ", rows.Take(Named))}{more})");
    }
}
