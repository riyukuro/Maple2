using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Ingest;

// Every splash row the ingest stores for a skill or an effect (with the played client when MS2_PLAYED_CLIENT_XML is
// set) that fires more than once on its own, placed as the field places it: it fires as often as its fireCount, at the
// times of GMS2 packets (RegionFireCountTests). Needs MS2_DATA_FOLDER, LOCALE and MS2_FEATURE_ENV as the ingest takes
// them: Assert.Ignore without the data pack, so CI runs none of it.
[NonParallelizable]
public class SplashFireDataTests {
    private sealed record Row(string Name, int FireCount, SkillEffectMetadataSplash Splash);

    private static List<Row>? rows;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (rows != null) {
            return;
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            string pack = Path.Combine(root!, "Xml.m2d");
            using var reader = new M2dReader(pack);
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null && FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            IReadOnlyList<StoredSkillMetadata> skills = MappedRows.Get("en", pack, played == null ? null : playedPath,
                language => new SkillMapper(reader, language, played));
            var effects = new AdditionalEffectMapper(reader, played);
            effects.Process();

            IEnumerable<(string Name, SkillEffectMetadata Effect)> placed = skills.SelectMany(skill => skill.Levels.SelectMany(level => level.Value.Skills
                    .Concat(level.Value.Motions.SelectMany(motion => motion.Attacks).SelectMany(attack => attack.Skills.Concat(attack.SkillsOnDamage)))
                    .Select(effect => ($"skill {skill.Id} level {level.Key}", effect))))
                .Concat(effects.Results.SelectMany(effect => effect.Skills.Concat(effect.TickSkills).Select(skill => ($"effect {effect.Id} level {effect.Level}", skill))));
            rows = placed.Where(row => row.Effect is { FireCount: > 1, Splash.OnlySensingActive: false })
                .Select(row => new Row($"{row.Name} -> {string.Join(",", row.Effect.Skills.Select(skill => skill.Id))}", row.Effect.FireCount, row.Effect.Splash!)).ToList();
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // The ms after its placing each fire of the row is due: the first at once (immediateActive) or after its delay and
    // one interval, the later ones an interval apart, an interval counting in whole steps of 100 ms. A wait past the
    // largest int is none, and an immediateActive row without an interval has its second fire with its first.
    private static List<long> Due(Row row) {
        (int interval, int delay) = (row.Splash.Interval, row.Splash.Delay);
        long step = Math.Max(100, (interval + 99) / 100 * 100);
        long wait = (long) delay + interval;
        long first = row.Splash.ImmediateActive || wait > int.MaxValue ? 0 : wait;
        int together = row.Splash.ImmediateActive && interval == 0 ? 1 : 0;
        return Enumerable.Range(0, row.FireCount).Select(i => first + Math.Max(0, i - together) * step).ToList();
    }

    private static void Check(Func<Row, bool> which, int least = 1, long late = long.MaxValue, long lateMs = 0) {
        var test = new TestGameSession();
        test.Start();
        var failures = new List<string>();
        List<Row> checkedRows = rows!.Where(which).ToList();
        foreach (IGrouping<(int, SkillEffectMetadataSplash), Row> same in checkedRows.GroupBy(row => (row.FireCount, row.Splash))) {
            Row row = same.First();
            List<long> due = Due(row);
            List<long> fires = RegionFireCountTests.Fires(test, row.Splash, row.FireCount, late, lateMs);
            bool onTime = late != long.MaxValue || fires.Zip(due, (fire, time) => fire - time).All(off => off is >= 0 and <= RegionFireCountTests.UpdateMs);
            if (fires.Count != due.Count || !onTime) {
                failures.Add($"{row.Name} ({same.Count()} rows; delay {row.Splash.Delay}, interval {row.Splash.Interval}, fireCount {row.FireCount}): "
                             + $"{fires.Count} fires at {string.Join(" ", fires.Take(6))}, due {string.Join(" ", due.Take(6))}");
            }
        }
        TestContext.Out.WriteLine($"{checkedRows.Count} of {rows!.Count} rows: {string.Join(", ", checkedRows.Select(row => row.Name.Split(' ')[^1]).Distinct().Take(20))}");
        Assert.Multiple(() => {
            Assert.That(checkedRows.Count, Is.GreaterThanOrEqualTo(least));
            Assert.That(failures, Is.Empty);
        });
    }

    [Test]
    public void EveryRowWithoutAnIntervalFiresItsWholeCount() => Check(row => row.Splash.Interval == 0);

    private static bool OnSteps(Row row) => row.Splash.Interval > 0 && row.Splash.Interval % 100 == 0;

    private static bool PastInt(Row row) => (long) row.Splash.Delay + row.Splash.Interval > int.MaxValue;

    [Test]
    public void EveryRowOfWholeStepsFiresItsWholeCount() => Check(row => OnSteps(row) && !PastInt(row));

    [Test]
    public void EveryRowBetweenStepsFiresOnTheNextStep() => Check(row => row.Splash.Interval > 0 && !OnSteps(row));

    // The GMS2 data has 7 such rows, the KMS2 data none.
    [Test]
    public void EveryRowWithADelayPastTheLargestIntFiresItsWholeCount() => Check(PastInt, least: 0);

    [Test]
    public void AHitchTakesNoFireFromAnyRow() => Check(_ => true, late: 200, lateMs: 900);
}
