using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// Recorded honest play through the move check (RecordedMoves), with the skills and rides of the data pack: no position
// of it may be refused, on a good line or a bad one, or the check may not refuse at all.
// Needs MS2_RECORDED_MOVES (a folder with kms2.tsv for a KR pack, gms2.tsv for a NA one) and what the ingest takes
// (MS2_DATA_FOLDER, LOCALE, MS2_FEATURE_ENV, MS2_PLAYED_CLIENT_XML): Assert.Ignore without them, so CI runs none of it.
// MS2_RECORDED_MOVES_OUT: the folder the rows are written to.
[NonParallelizable]
public class RecordedMovesDataTests {
    private sealed class PackData(Dictionary<int, StoredSkillMetadata> skills, Dictionary<int, RideMetadata> rides) : RecordedMoves.IData {
        public IEnumerable<SkillMetadataMotionProperty> Motions => skills.Values.SelectMany(skill => skill.Levels.Values).SelectMany(level => level.Motions).Select(motion => motion.MotionProperty);
        public IEnumerable<RideMetadata> Rides => rides.Values;

        private SkillMetadataMotion? Motion(int skillId, short level, int motion) =>
            skills.TryGetValue(skillId, out StoredSkillMetadata? skill) && skill.Levels.TryGetValue(level, out SkillMetadataLevel? data)
                ? data.Motions.ElementAtOrDefault(motion) : null;

        public float CastDistance(int skillId, short level, byte motion) =>
            skills.TryGetValue(skillId, out StoredSkillMetadata? skill) && skill.Levels.TryGetValue(level, out SkillMetadataLevel? data) ? MoveRules.CastDistance(data) : 0;

        public (int Type, float Distance, float Duration)? Push(int skillId, short level, int motion, int attack) =>
            Motion(skillId, level, motion)?.Attacks.ElementAtOrDefault(attack)?.Damage.Push is { Type: not 0 } push ? (push.Type, push.Distance, push.Duration) : null;

        public float RideBound(int rideId) =>
            rides.TryGetValue(rideId, out RideMetadata? ride) ? RideSpeed.MaxDistance(ride.Speed, 0, 0) : MoveRules.MaxDistance;

        public float RidePerSecond(int rideId) => rides.TryGetValue(rideId, out RideMetadata? ride) ? RideSpeed.MaxPerSecond(ride.Speed, 0, 0) : 0;
    }

    private PackData data = null!;
    private string set = "";
    private string[][] rows = null!;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? folder = Environment.GetEnvironmentVariable("MS2_RECORDED_MOVES");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || string.IsNullOrEmpty(folder)) {
            Assert.Ignore("MS2_DATA_FOLDER or MS2_RECORDED_MOVES is not set");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        set = locale == "KR" ? "kms2" : "gms2";
        string recorded = Path.Combine(folder!, set + ".tsv");
        if (!System.IO.File.Exists(recorded)) {
            Assert.Ignore("no recorded moves for " + locale);
        }
        rows = System.IO.File.ReadLines(recorded).Where(line => line[0] is not ('B' or 'T')).Select(line => line.Split('\t')).ToArray();

        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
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
            string? playedFile = played == null ? null : playedPath;
            data = new PackData(
                MappedRows.Get("en", pack, playedFile, language => new SkillMapper(reader, language, played)).ToDictionary(skill => skill.Id),
                MappedRows.Get("en", pack, playedFile, _ => new RideMapper(reader, played)).ToDictionary(ride => ride.Id));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // The skills that push or pull the players near them come with their speed, a boss's of five times a run too.
    [Test]
    public void TheSkillsThatPushPlayers_AreKnown() {
        SkillMetadataMotionProperty[] pushes = data.Motions.Where(motion => motion.PushSpeed > 0).ToArray();
        TestContext.Out.WriteLine($"{set}: {pushes.Length} motions push, at most {pushes.Max(motion => motion.PushSpeed)} units a second within {pushes.Max(motion => motion.PushReach)}");
        Assert.That(pushes, Has.Length.GreaterThan(50));
        Assert.That(pushes.Where(motion => motion.PushReach > 1000).Max(motion => motion.PushSpeed), Is.EqualTo(1800));
        Assert.That(pushes.All(motion => motion.PushReach > 0));
    }

    // No ride of the data goes a way in a second its bound does not hold, at the highest rates.
    [Test]
    public void EveryRide_StaysWithinItsBound() {
        foreach (RideMetadata ride in data.Rides) {
            float fastest = Math.Max(Math.Max(ride.Speed.WalkSpeed, ride.Speed.RunSpeed), Math.Max(ride.Speed.RunXSpeed, ride.Speed.SwimSpeed)) * 100 * RideSpeed.MaxMoveRate * 1.25f;
            Assert.That(fastest, Is.LessThanOrEqualTo(RideSpeed.MaxPerSecond(ride.Speed, 0, 0) + 0.1f), $"ride {ride.Id}");
            Assert.That(fastest, Is.LessThan(RideSpeed.MaxDistance(ride.Speed, 0, 0)), $"ride {ride.Id}");
        }
    }

    [TestCaseSource(typeof(RecordedMoves), nameof(RecordedMoves.Lines))]
    public void HonestPlayIsNotPutBack(string line) {
        RecordedMoves.Result result = RecordedMoves.Replay(rows, line, data);
        string summary = $"{set}, {line}: {result.Files} files ({result.FilesLeftOut} left out), {result.Positions} positions, {result.Held} of them held on an npc, "
            + $"{result.OldNumbers} syncs with an old number, {result.BeforeEntry} positions from before a field entry; the least left of the budget {result.LeastBudget:F0} units ({result.LeastAt}); found: "
            + (result.Found.Count == 0 ? "none" : string.Join(", ", result.Found.GroupBy(found => found.Kind).Select(kind => $"{kind.Key} {kind.Count()}")));
        TestContext.Out.WriteLine(summary + "\n" + string.Join('\n', result.Found.Take(30)));
        if (Environment.GetEnvironmentVariable("MS2_RECORDED_MOVES_OUT") is { Length: > 0 } output) {
            System.IO.File.WriteAllText(Path.Combine(output, $"recorded-moves-{set}-{line.Replace(' ', '-')}.txt"), summary + "\n" + string.Join('\n', result.Found));
        }
        Assert.That(result.Positions, Is.GreaterThan(100_000));
        Assert.That(result.Found, Is.Empty, summary);
    }
}
