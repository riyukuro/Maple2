using System.Diagnostics;
using Maple2.Database.Extensions;
using Maple2.Database.Model.Metadata;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.Tools.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Maple2.File.Ingest;

// What a table's mapper takes from the rows of other tables, as one digest: the mapper has to run again when it is
// another one than at its last run.
public sealed class ImportFact(string name, string[] from, Func<uint> digest, Action? load = null) {
    public string Name => "@" + name;
    // The tables whose rows it is made of; none when it is made of something else, and is then always compared.
    public IReadOnlyList<string> From => from;

    private bool ready;
    private uint? value;

    // The mapper that makes it has run: nothing to read back from the database.
    public void Made() => ready = true;

    public uint Digest() {
        if (!ready) {
            load?.Invoke();
            ready = true;
        }
        return value ??= digest();
    }
}

// The import of the tables, all of them or a part (--only). Beside each table's checksum the import keeps what the table
// was made from (PackReads, ImportFact) in rows of the checksum table, "READ <table> <source>". A part import reads the
// named tables again, and with them every table one of whose sources is another one now; for the rest the rows a full
// import would give are the ones that are there.
//
// A full import writes each table in a transaction of its own, a part import all of them in one: what stops it leaves the
// database as it was.
public sealed class ImportRun : IDisposable {
    private const string Prefix = "READ ";
    private const string SettingsGroup = "settings";
    private const string From = "FROM";
    private const string Until = "UNTIL";
    private const int ReasonsShown = 3;

    private readonly DbContext context;
    private readonly PackReads reads;
    private readonly IReadOnlySet<string>? only;
    private readonly Func<IEnumerable<(string Name, uint Value)>> settings;
    private readonly DateTime now;
    private readonly TextWriter log;
    private readonly Dictionary<string, Dictionary<string, uint>> stored = new();
    private readonly Dictionary<string, string[]> tied = new();
    private readonly HashSet<string> changed = [];
    private readonly List<string> ran = [];
    private readonly List<string> kept = [];
    private readonly IDbContextTransaction? whole;
    private readonly string? everything;
    private bool storing;
    private bool ended;

    // `only` null: all tables.
    public ImportRun(DbContext context, PackReads reads, Func<IEnumerable<(string Name, uint Value)>> settings, IReadOnlySet<string>? only, DateTime now, TextWriter log) {
        this.context = context;
        this.reads = reads;
        this.only = only;
        this.settings = settings;
        this.now = now;
        this.log = log;
        foreach (TableChecksum row in context.Set<TableChecksum>().AsNoTracking().Where(row => row.TableName.StartsWith(Prefix)).ToList()) {
            string[] parts = row.TableName.Split(' ', 3);
            if (!stored.TryGetValue(parts[1], out Dictionary<string, uint>? group)) {
                stored.Add(parts[1], group = new Dictionary<string, uint>());
            }
            group[parts[2]] = row.Crc32C;
        }
        if (only == null) {
            // While the tables are written one after the other, they are not all of one state; the settings' rows say that
            // they are, and are back at the end.
            context.Set<TableChecksum>().Where(row => row.TableName.StartsWith($"{Prefix}{SettingsGroup} ")).ExecuteDelete();
            return;
        }
        everything = SettingsReason();
        if (everything != null) {
            log.WriteLine($"All tables are read, not only the named ones: {everything}.".ColorYellow());
        }
        whole = context.Database.BeginTransaction();
    }

    private string? SettingsReason() {
        if (!stored.TryGetValue(SettingsGroup, out Dictionary<string, uint>? old)) {
            return "the last import did not end, or it was made by a version that kept no list of its sources";
        }
        (string Name, uint Value)[] current = settings().ToArray();
        string[] other = current.Where(setting => !old.TryGetValue(setting.Name, out uint value) || value != setting.Value).Select(setting => setting.Name)
            .Concat(old.Keys.Except(current.Select(setting => setting.Name))).ToArray();
        return other.Length == 0 ? null : $"not the same as at the last import: {Few(other)}";
    }

    // The tables whose mappers work on one value together: they run together.
    public void Tie(params string[] tables) {
        foreach (string table in tables) {
            tied[table] = tables;
        }
    }

    public bool Changed(string table) => changed.Contains(table);
    public bool Ran(string table) => ran.Contains(table);

    // Why the table has to be read; null when its rows are what they would be.
    private string? Reason(string table, IReadOnlyList<ImportFact> needs) {
        if (only == null || everything != null || only.Contains(table)) {
            return string.Empty;
        }
        if (OwnReason(table) is { } own) {
            return own;
        }
        if (tied.TryGetValue(table, out string[]? others) && others.FirstOrDefault(other => only.Contains(other) || OwnReason(other) != null) is { } with) {
            return $"it is made together with {with}";
        }
        foreach (ImportFact fact in needs.Where(fact => fact.From.Count == 0 || fact.From.Any(changed.Contains))) {
            if (!stored[table].TryGetValue(fact.Name, out uint old) || old != fact.Digest()) {
                return fact.From.Count == 0 ? $"not the same as at its last import: {fact.Name}" : $"what it takes from {string.Join(", ", fact.From.Where(changed.Contains))} is not the same";
            }
        }
        return null;
    }

    private string? OwnReason(string table) {
        if (!stored.TryGetValue(table, out Dictionary<string, uint>? old)) {
            return "its sources are not known";
        }
        uint time = Seconds(now);
        if (old.TryGetValue(Until, out uint until) && time >= until || old.TryGetValue(From, out uint from) && time < from) {
            return "its rows follow the date";
        }
        string[] other = old.Where(source => source.Key.Contains(':') && reads.Digest(source.Key) != source.Value).Select(source => source.Key).ToArray();
        return other.Length == 0 ? null : $"not the same as at its last import: {Few(other)}";
    }

    private static string Few(string[] names) =>
        string.Join(", ", names.Order(StringComparer.Ordinal).Take(ReasonsShown)) + (names.Length > ReasonsShown ? $" and {names.Length - ReasonsShown} more" : string.Empty);

    // Maps and writes one table, unless a part import can leave it. `needs`: what its mapper takes from other tables.
    public void Step<T>(Func<TypeMapper<T>> create, params ImportFact[] needs) where T : class {
        string table = context.GetTableName<T>() ?? throw new InvalidOperationException($"{typeof(T).Name} has no table");
        if (Reason(table, needs) is not { } reason) {
            kept.Add(table);
            return;
        }
        if (reason.Length > 0) {
            log.WriteLine($"Taken along: {table} ({reason})".ColorYellow());
        }
        var facts = needs.Select(fact => (Name: fact.Name, Value: fact.Digest())).ToList();

        log.Write($"Processing {table}... ");
        TypeMapper<T> mapper = null!;
        uint crc32C = 0;
        PackReads.Scope scope = PackReads.In(() => {
            mapper = create();
            crc32C = mapper.Process();
        });
        log.WriteLine($"Finished in {mapper.ElapsedMilliseconds}ms");

        using IDbContextTransaction? own = whole == null ? context.Database.BeginTransaction() : null;
        if (Write(table, mapper, crc32C)) {
            changed.Add(table);
        }
        WriteSources(table, scope.Buckets.Select(bucket => (bucket, reads.Digest(bucket) ?? 0)).Concat(facts).Concat(Window(scope.Times)));
        own?.Commit();
        context.ChangeTracker.Clear();
        ran.Add(table);
    }

    private bool Write<T>(string table, TypeMapper<T> mapper, uint crc32C) where T : class {
        TableChecksum? checksum = context.Find<TableChecksum>(table);
        if (checksum != null) {
            if (checksum.Crc32C == crc32C) {
                log.WriteLine($"Table {table} is up-to-date".ColorGreen());
                return false;
            }
            checksum.Crc32C = crc32C;
            log.WriteLine($"Table {table} outdated".ColorRed());
            int result = context.Database.ExecuteSqlRaw(@$"DELETE FROM `{table}`");
            log.WriteLine($"Removed table {table} rows: {result}");
        } else {
            context.Add(new TableChecksum { TableName = table, Crc32C = crc32C });
        }

        Stopwatch stopwatch = Stopwatch.StartNew();
        foreach (T result in mapper.Results) {
            context.Add(result);
        }
        context.SaveChanges();
        log.WriteLine($"Wrote {mapper.Results.Count} entries to {table} in {stopwatch.ElapsedMilliseconds}ms");
        return true;
    }

    // The time the rows stay what they are: this day, or less when one of the times they depend on lies in it.
    private IEnumerable<(string, uint)> Window(IEnumerable<DateTime> times) {
        DateTime[] all = times.ToArray();
        if (all.Length == 0) {
            return [];
        }
        DateTime from = all.Where(time => time <= now).Append(now.Date).Max();
        DateTime until = all.Where(time => time > now).Append(now.Date.AddDays(1)).Min();
        return [(From, Seconds(from)), (Until, Seconds(until))];
    }

    private static uint Seconds(DateTime time) => (uint) Math.Clamp((time - DateTime.UnixEpoch).TotalSeconds, 0, uint.MaxValue);

    private void WriteSources(string group, IEnumerable<(string Name, uint Value)> sources) {
        string prefix = $"{Prefix}{group} ";
        context.Set<TableChecksum>().Where(row => row.TableName.StartsWith(prefix)).ExecuteDelete();
        context.AddRange(sources.Select(source => new TableChecksum { TableName = prefix + source.Name, Crc32C = source.Value }));
        context.SaveChanges();
    }

    // The end of the import: every table is written, or none.
    public void Finish() {
        // Asked again: a pack file read between two tables is in them, and the next part import then says what it misses.
        WriteSources(SettingsGroup, settings());
        storing = true;
        whole?.Commit();
        ended = true;
        context.ChangeTracker.Clear();
        if (only != null) {
            log.WriteLine($"Read: {string.Join(", ", ran)}. Written: {(changed.Count == 0 ? "none, the rows are the same" : string.Join(", ", ran.Where(changed.Contains)))}.");
            if (kept.Count > 0) {
                log.WriteLine($"Not read, nothing they are made from is another: {string.Join(", ", kept)}.");
            }
        }
        if (changed.Count > 0 && stored.Count > 0) {
            // A server reads a row when it first needs it, and keeps it.
            log.WriteLine("Restart the servers if they run: until then they work with old and new rows side by side.".ColorYellow());
        }
    }

    // What the owner has in the database when an error stops the import here; null once it is through.
    public string? Stopped() {
        if (ended) {
            return null;
        }
        if (whole == null) {
            return "The import was stopped: some tables can be new and the others as before. Run it again before the servers use the database.";
        }
        // The answer to the commit can be lost after the database has done it.
        return storing ? "The import was stopped while the database stored it: all of it is there, or nothing. Run it again."
            : "The import was stopped: nothing was changed, the database is as it was before.";
    }

    public void Dispose() => whole?.Dispose();
}
