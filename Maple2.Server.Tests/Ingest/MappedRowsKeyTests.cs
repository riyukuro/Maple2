using System;
using System.Collections.Generic;
using System.IO;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using NUnit.Framework;

namespace Maple2.Server.Tests.Ingest;

// MappedRows serves a cached row set only for the same input: every part of the key (row type, language, pack path,
// played client path, filter locale, each feature and its value) maps again when it changes, and the first rows come
// back once the input is the same again. No data pack: the mapper is a stub that counts its runs.
[NonParallelizable]
public class MappedRowsKeyTests {
    private sealed record Row(int Value);

    private sealed class CountingMapper : TypeMapper<Row> {
        public static int Runs;
        protected override IEnumerable<Row> Map() {
            Runs++;
            yield return new Row(Runs);
        }
    }

    // Callers share the cached list, so they get a read-only view of it (a cast back to List<T> to add or remove rows
    // fails at the cast).
    [Test]
    public void CallersGetAReadOnlyView() {
        string pack = Path.Combine(Path.GetTempPath(), $"mapped-rows-view-{Guid.NewGuid():N}", "Xml.m2d");
        IReadOnlyList<Row> rows = MappedRows.Get("en", pack, null, _ => new CountingMapper());
        Assert.That(rows, Is.Not.InstanceOf<List<Row>>());
        Assert.That(MappedRows.Get("en", pack, null, _ => new CountingMapper())[0], Is.SameAs(rows[0]));
    }

    private string savedLocale = "";
    private Dictionary<string, int> savedFeatures = new();

    [SetUp]
    public void SaveFilter() {
        savedLocale = FeatureLocaleFilter.Locale;
        savedFeatures = FeatureLocaleFilter.Features;
        FeatureLocaleFilter.Features = new Dictionary<string, int>(savedFeatures);
    }

    [TearDown]
    public void RestoreFilter() {
        FeatureLocaleFilter.Locale = savedLocale;
        FeatureLocaleFilter.Features = savedFeatures;
    }

    [Test]
    public void EveryKeyPartMapsAgainAndTheSameInputGetsTheSameRows() {
        // a pack path of this test only, so no other fixture's rows share the key
        string pack = Path.Combine(Path.GetTempPath(), $"mapped-rows-key-{Guid.NewGuid():N}", "Xml.m2d");
        Row Get(string language = "en", string? played = null) =>
            MappedRows.Get(language, pack, played, _ => new CountingMapper())[0];

        int start = CountingMapper.Runs;
        Row first = Get();
        Assert.That(CountingMapper.Runs, Is.EqualTo(start + 1));
        Assert.That(Get(), Is.SameAs(first), "same input");

        Assert.That(Get(language: "kr"), Is.Not.SameAs(first), "language");
        Assert.That(Get(played: pack + ".played"), Is.Not.SameAs(first), "played client");
        Assert.That(MappedRows.Get("en", pack + "2", null, _ => new CountingMapper())[0], Is.Not.SameAs(first), "pack path");

        FeatureLocaleFilter.Locale = savedLocale + "X";
        Assert.That(Get(), Is.Not.SameAs(first), "filter locale");
        FeatureLocaleFilter.Locale = savedLocale;

        FeatureLocaleFilter.Features["MappedRowsKeyTest"] = 1;
        Row added = Get();
        Assert.That(added, Is.Not.SameAs(first), "feature added");
        FeatureLocaleFilter.Features["MappedRowsKeyTest"] = 2;
        Assert.That(Get(), Is.Not.SameAs(first).And.Not.SameAs(added), "feature value");
        FeatureLocaleFilter.Features.Remove("MappedRowsKeyTest");

        int runs = CountingMapper.Runs;
        Assert.That(Get(), Is.SameAs(first), "input restored");
        Assert.That(CountingMapper.Runs, Is.EqualTo(runs), "no new map for a known input");
    }
}
