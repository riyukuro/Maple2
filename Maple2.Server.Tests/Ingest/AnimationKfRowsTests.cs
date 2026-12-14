using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The animation rows of the npc models anikeytext.xml lacks, read from the models' kfm and kf files
// (AnimationMapper.FromModel). Needs MS2_DATA_FOLDER (Xml.m2d and Resource/Model/Npc.m2d), LOCALE and MS2_FEATURE_ENV
// as the ingest takes them: Assert.Ignore without the data pack.
[NonParallelizable]
public class AnimationKfRowsTests {
    private static string Root() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))
            || !System.IO.File.Exists(Path.Combine(root, "Resource/Model/Npc.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Resource/Model/Npc.m2d");
        }
        return root!;
    }

    private static string Json(AnimationMetadata row) => JsonSerializer.Serialize(row, PropertyBuilderExtensions.Options);

    private static List<AnimationMetadata> Rows(M2dReader xml, M2dReader? npc) {
        var mapper = new AnimationMapper(xml, npc);
        mapper.Process();
        return mapper.Results.ToList();
    }

    // The kf reading gives the rows anikeytext.xml has: for every model of both, the generated row is the anikeytext
    // row, so the rows it adds are what the client's keys are.
    [Test]
    public void KfRowsMatchAniKeyText() {
        string root = Root();
        using var xml = new M2dReader(Path.Combine(root, "Xml.m2d"));
        using var npc = new M2dReader(Path.Combine(root, "Resource/Model/Npc.m2d"));
        Dictionary<string, AnimationMetadata> listed = Rows(xml, null)
            .GroupBy(row => row.Model, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);

        int compared = 0;
        var mismatches = new List<string>();
        foreach (PackFileEntry entry in npc.Files.Where(file => file.Name.EndsWith(".kfm", StringComparison.OrdinalIgnoreCase))) {
            string model = Path.GetFileNameWithoutExtension(entry.Name);
            if (!listed.TryGetValue(model, out AnimationMetadata? expected)) {
                continue;
            }
            compared++;
            AnimationMetadata? actual = AnimationMapper.FromModel(npc, entry.Name);
            if (actual == null) {
                mismatches.Add($"{model}: no row");
                continue;
            }
            if (Json(actual) == Json(expected)) {
                continue;
            }
            mismatches.Add($"{model}: {Diff(expected, actual)}");
        }
        TestContext.Out.WriteLine($"compared {compared}, mismatched {mismatches.Count}");
        foreach (string line in mismatches.Take(60)) {
            TestContext.Out.WriteLine(line);
        }
        // KMS data: 2227 of 2237 the same. The other 10 are anikeytext.xml written from older files than the pack ships
        // (23000089_b_blackbean.xml has a p99 key at 1.2 that anikeytext.xml lacks, 22000064's attack_01_c.kf no
        // longer has the key anikeytext.xml lists at 0.00001, two dummies' and two rides' kfms changed): those keep the
        // anikeytext.xml row, which the next test holds.
        Assert.That(compared, Is.GreaterThan(1000));
        Assert.That(mismatches.Count, Is.LessThanOrEqualTo(compared / 100), string.Join('\n', mismatches.Take(20)));
    }

    // The npc model pack only adds rows: the anikeytext.xml rows come first, the same rows in the same order.
    [Test]
    public void AniKeyTextRowsUnchanged() {
        string root = Root();
        using var xml = new M2dReader(Path.Combine(root, "Xml.m2d"));
        using var npc = new M2dReader(Path.Combine(root, "Resource/Model/Npc.m2d"));
        List<AnimationMetadata> before = Rows(xml, null);
        List<AnimationMetadata> after = Rows(xml, npc);
        Assert.That(after.Count, Is.GreaterThanOrEqualTo(before.Count));
        // KMS anikeytext.xml lacks 50 shipped npc models; the GMS2 one lists every model its npc pack ships, so it gets none.
        if (Maple2.Tools.Locale.TryRead(out string locale, out _) && locale == "KR") {
            Assert.That(after.Count, Is.GreaterThan(before.Count));
        }
        for (int i = 0; i < before.Count; i++) {
            Assert.That(Json(after[i]), Is.EqualTo(Json(before[i])), before[i].Model);
        }
        var listed = new HashSet<string>(before.Select(row => row.Model), StringComparer.OrdinalIgnoreCase);
        Assert.That(after.Skip(before.Count).Where(row => listed.Contains(row.Model)), Is.Empty, "a model given twice");
        TestContext.Out.WriteLine($"anikeytext.xml rows {before.Count}, added {after.Count - before.Count}");
    }

    // Every npc of the data pack (NpcMapper) whose model the npc pack ships a kfm for has an animation row: its casts
    // find their sequences (AnimationManager.TryPlaySequence). Before, 54 npcs had none, among them 23000400's
    // 23000400_B_BlueLuke and 61100150's blackbean.
    [Test]
    public void EveryNpcModelHasRow() {
        string root = Root();
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");

        List<NpcMetadata> npcs;
        List<AnimationMetadata> before;
        List<AnimationMetadata> after;
        HashSet<string> shipped;
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xml = new M2dReader(Path.Combine(root, "Xml.m2d"));
            using var npc = new M2dReader(Path.Combine(root, "Resource/Model/Npc.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? enabled = FeatureLevels.PlayedEnabled(played, locale, env, out int _);
                if (enabled != null) {
                    FeatureLocaleFilter.Features = enabled;
                }
            }
            npcs = MappedRows.Get("en", Path.Combine(root, "Xml.m2d"), played == null ? null : playedPath,
                language => new NpcMapper(xml, language, played)).ToList();
            before = Rows(xml, null);
            after = Rows(xml, npc);
            shipped = npc.Files.Where(file => file.Name.EndsWith(".kfm", StringComparison.OrdinalIgnoreCase))
                .Select(file => Path.GetFileNameWithoutExtension(file.Name))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        } finally {
            FeatureLocaleFilter.Features = features;
        }

        List<string> Lacking(List<AnimationMetadata> rows) {
            var models = new HashSet<string>(rows.Select(row => row.Model), StringComparer.OrdinalIgnoreCase);
            return npcs.Where(row => !string.IsNullOrEmpty(row.Model.Name) && !models.Contains(row.Model.Name))
                .Select(row => $"{row.Id} {row.Model.Name}{(shipped.Contains(row.Model.Name) ? "" : " (no kfm)")}")
                .ToList();
        }
        List<string> lackedBefore = Lacking(before);
        List<string> lackingAfter = Lacking(after);
        TestContext.Out.WriteLine($"npcs {npcs.Count}; without a row: before {lackedBefore.Count}, after {lackingAfter.Count}");
        foreach (string line in lackedBefore) {
            TestContext.Out.WriteLine($"  before: {line}");
        }
        foreach (string line in lackingAfter) {
            TestContext.Out.WriteLine($"  after: {line}");
        }
        // 23000400 is a KMS npc (the GMS2 data has no such npc).
        if (locale == "KR") {
            Assert.That(lackedBefore.Any(line => line.StartsWith("23000400 ")), Is.True, "the case this fixes");
        }
        Assert.That(lackingAfter.Where(line => !line.EndsWith(" (no kfm)")), Is.Empty);
    }

    private static string Diff(AnimationMetadata expected, AnimationMetadata actual) {
        var parts = new List<string>();
        if (expected.Model != actual.Model) {
            parts.Add($"model {expected.Model} vs {actual.Model}");
        }
        if (!expected.Sequences.Keys.SequenceEqual(actual.Sequences.Keys)) {
            parts.Add($"sequences [{string.Join(',', expected.Sequences.Keys)}] vs [{string.Join(',', actual.Sequences.Keys)}]");
        }
        foreach ((string name, AnimationSequenceMetadata sequence) in expected.Sequences) {
            if (!actual.Sequences.TryGetValue(name, out AnimationSequenceMetadata? other)) {
                continue;
            }
            if (sequence.Id != other.Id || sequence.Time != other.Time) {
                parts.Add($"{name} id/time {sequence.Id}/{sequence.Time:R} vs {other.Id}/{other.Time:R}");
            }
            string a = string.Join(' ', sequence.Keys.Select(key => $"{key.Name}@{key.Time:R}"));
            string b = string.Join(' ', other.Keys.Select(key => $"{key.Name}@{key.Time:R}"));
            if (a != b) {
                parts.Add($"{name} keys [{a}] vs [{b}]");
            }
            if (parts.Count > 3) {
                break;
            }
        }
        return string.Join("; ", parts);
    }
}
