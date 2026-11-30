using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Force.Crc32;
using Maple2.Database.Extensions;

namespace Maple2.File.Ingest.Mapper;

public abstract class TypeMapper<T> where T : class {
    private readonly Stopwatch stopwatch;
    private readonly List<T> results;

    public bool Complete { get; private set; }

    public IReadOnlyCollection<T> Results => Complete ? results : Array.Empty<T>();

    public long ElapsedMilliseconds => stopwatch.ElapsedMilliseconds;

    protected TypeMapper() {
        stopwatch = new Stopwatch();
        results = [];
    }

    public uint Process() {
        if (Complete) {
            throw new InvalidOperationException($"{typeof(T)} has already been mapped.");
        }

        // Seeded with the stored JSON's version, so a table stored in an older JSON is written again (StoredJson).
        // Each record is hashed as the store writes it: default options leave out a value pair's or a matrix's values,
        // so a data change in one of them alone would leave the table "up-to-date".
        uint crc32C = Crc32CAlgorithm.Append(0, BitConverter.GetBytes(StoredJson.Format));
        stopwatch.Start();
        foreach (T result in Map()) {
            crc32C = Crc32CAlgorithm.Append(crc32C, Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, PropertyBuilderExtensions.Options)));
            results.Add(result);
        }
        stopwatch.Stop();
        Complete = true;

        return crc32C;
    }

    protected abstract IEnumerable<T> Map();
}
