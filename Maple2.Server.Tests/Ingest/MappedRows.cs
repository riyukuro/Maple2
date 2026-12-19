using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The rows of the ingest's mappers for the data tests, mapped once per test run for each input. The data fixtures
// mapped the same rows again and again (skills in four fixtures, npcs in four, quests six times, scripts twice), each a
// full pass over the data pack. A mapper's rows depend on the files it reads, its language and the process-wide feature
// filter at map time (FeatureLocaleFilter.Locale and Features, which each fixture sets before it maps), so the key holds
// all of them: a fixture under another filter (NpcDataRulesTests maps npcs without the played client's features) maps
// its own rows. The rows are shared between the fixtures that read them; tests must not change them.
internal static class MappedRows {
    private static readonly ConcurrentDictionary<string, Lazy<object>> Cache = new();

    // The rows of the mapper create builds for the language, from the pack at xmlPath and the played client at
    // playedPath (null when the mapper gets no played client), under the current feature filter.
    public static IReadOnlyList<T> Get<T>(string language, string xmlPath, string? playedPath, Func<string, TypeMapper<T>> create)
        where T : class {
        string key = string.Join('|', typeof(T).FullName, language, Path.GetFullPath(xmlPath),
            playedPath == null ? "no played client" : Path.GetFullPath(playedPath), FilterState());
        var rows = (List<T>) Cache.GetOrAdd(key, _ => new Lazy<object>(() => {
            TypeMapper<T> mapper = create(language);
            mapper.Process();
            return mapper.Results.ToList();
        })).Value;

        // NpcMapper also fills NpcMapper.NpcMetadataById (MapEntityMapper reads it) with each row it gives, in order;
        // rows taken from the cache do the same, so the table holds what a new mapper would have left in it.
        if (rows is List<NpcMetadata> npcs) {
            foreach (NpcMetadata npc in npcs) {
                NpcMapper.NpcMetadataById[npc.Id] = npc;
            }
        }
        // a read-only view: the shared list cannot be added to or cut by a caller (the rows themselves are records)
        return rows.AsReadOnly();
    }

    // The comparer is part of the state: the filter looks names up through it (a row naming "event" is on with
    // FeatureLevels' comparer, off with an exact one), so the same levels under another comparer map other rows.
    private static string FilterState() =>
        FeatureLocaleFilter.Locale + "|" + (FeatureLocaleFilter.Features.Comparer.Equals(FeatureLevels.NameComparer) ? "names without case" : "exact names")
        + "|" + string.Join(',', FeatureLocaleFilter.Features
            .OrderBy(feature => feature.Key, StringComparer.Ordinal)
            .Select(feature => $"{feature.Key}={feature.Value}"));
}
