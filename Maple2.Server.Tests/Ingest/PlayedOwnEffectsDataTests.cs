using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The effects only the played client has, and what the ingest leaves out of them. Needs MS2_DATA_FOLDER (the data
// pack's folder, with Xml.m2d), LOCALE and MS2_PLAYED_CLIENT_XML; Assert.Ignore without them.
[NonParallelizable]
public class PlayedOwnEffectsDataTests {
    [Test]
    public void OnlyTheSkillCooldownChangeIsLeftOut() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML are not set to data packs");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var played = new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (FeatureLevels.PlayedEnabled(played, locale, env, out int _) is { } enabled) {
                FeatureLocaleFilter.Features = enabled;
            }
            HashSet<int> pack = new AdditionalEffectParser(reader).Parse().Select(effect => effect.Item1).ToHashSet();
            var abilities = new ClientSpecialAbility(played, reader);
            var finals = new FinalStatusRows(reader);
            Dictionary<int, PlayedClientAdditionalEffects.Entry> own = PlayedClientAdditionalEffects.Read(played.Files
                    .Where(file => PlayedClientAdditionalEffects.IsAdditionalFile(file.Name)).Select(file => played.GetXmlDocument(file)), ClientListedRows.Available)
                .Where(pair => !pack.Contains(pair.Key) && pair.Value.Rows.Count > 0).ToDictionary(pair => pair.Key, pair => pair.Value);
            Dictionary<int, string> left = own.Select(pair => (pair.Key, Unread: AdditionalEffectMapper.LeftOut(pair.Key, pair.Value, abilities, finals, out _)))
                .Where(row => row.Unread.Count > 0).ToDictionary(row => row.Key, row => string.Join(" ", row.Unread.Distinct()));
            TestContext.Out.WriteLine($"{own.Count - left.Count} taken over ({own.Where(pair => !left.ContainsKey(pair.Key)).Sum(pair => pair.Value.Rows.Count)} levels), "
                                      + $"left out: {string.Join(", ", left.OrderBy(pair => pair.Key).Select(pair => $"{pair.Key} {pair.Value}"))}");

            // The two party fires: 575/650/725 with one ally or more, 400/325/250 with none.
            string Ranges(int id) => string.Join(" ", AdditionalEffectMapper.PlayedOnly(own[id]).Select(data => {
                BeginConditionTarget.TargetCheck range = data.conditionSkill.Single().Convert().Condition!.Condition.Owner!.InRange!;
                return $"{range.RangeDistance}:{range.Compare}:{range.RangeCount}:{range.Friendly}";
            }));
            Assert.Multiple(() => {
                Assert.That(left.Keys, Is.EquivalentTo(new[] { 10300279 }));
                Assert.That(Ranges(40600060), Is.EqualTo("575:GreaterEquals:1:2 650:GreaterEquals:1:2 725:GreaterEquals:1:2"));
                Assert.That(Ranges(40600070), Is.EqualTo("400:Less:1:2 325:Less:1:2 250:Less:1:2"));
                // Their feature (DungeonOS04) is above the played client's level, so no row of theirs is read.
                Assert.That(own.Keys.Where(id => id is >= 44190001 and <= 44190015), Is.Empty);
            });
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
