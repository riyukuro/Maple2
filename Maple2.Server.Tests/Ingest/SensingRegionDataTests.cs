using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using M2dXmlGenerator;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Util;
using Maple2.Server.Tests.Game;
using Maple2.Tools;

namespace Maple2.Server.Tests.Ingest;

// Every splash row of the data pack that fires only once something enters its region (onlySensingActive), as the
// ingest maps it (TriggerSkill.Convert), placed as the field places it (FieldSkill): the region looks from the
// moment it is placed, a look that finds no one keeps it waiting, and it is gone once its life (SplashTiming.SensingLife)
// ends. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes
// them: the test calls Assert.Ignore without the data pack, so CI runs none of it.
[NonParallelizable]
public class SensingRegionDataTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed record Row(int Skill, short Level, int SplashSkill, int FireCount, SkillEffectMetadataSplash Splash);

    private static List<Row> Rows() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        var rows = new List<Row>();
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        foreach ((int id, string _, SkillData data) in new SkillParser(reader, "en").Parse()) {
            foreach (SkillLevelData level in data.level) {
                IEnumerable<TriggerSkill> triggers = level.conditionSkill
                    .Concat(level.motion.SelectMany(motion => motion.attack).SelectMany(attack => attack.conditionSkill));
                foreach (TriggerSkill trigger in triggers) {
                    SkillEffectMetadata effect = trigger.Convert();
                    if (effect.Splash is { OnlySensingActive: true } splash) {
                        foreach (SkillEffectMetadata.Skill skill in effect.Skills) {
                            rows.Add(new Row(id, level.value, skill.Id, effect.FireCount, splash));
                        }
                    }
                }
            }
        }
        return rows;
    }

    private static SkillMetadata Skill(int id) {
        var level = (SkillMetadataLevel) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataLevel)) with {
            Skills = [],
            Motions = [new SkillMetadataMotion(new SkillMetadataMotionProperty("", 1, 0, false), [], new Dictionary<string, byte>())],
            OnlyManualActiveSplash = false,
        };
        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        return new SkillMetadata(id, 1, null, property, null!, level);
    }

    private static void SetTick(FieldManager field, long tick) {
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(field, tick);
    }

    [Test]
    public void EverySensingRegionLooksForItsWholeLife() {
        List<Row> rows = Rows();
        Assert.That(rows, Is.Not.Empty, "the data pack holds sensing splash rows (Med Kit 10600092, a pet snare's 93000002)");

        var test = new TestGameSession();
        test.Start();
        FieldManager field = test.Session.Field!;
        var failures = new List<string>();
        foreach (Row row in rows) {
            long life = SplashTiming.SensingLife(row.Splash.Delay, row.Splash.Interval, row.Splash.RemoveDelay, row.FireCount);
            SetTick(field, 1_000);
            var region = new FieldSkill(field, 905, test.Session.Player, Skill(row.SplashSkill), row.FireCount, row.Splash, Vector3.Zero) {
                Position = Vector3.Zero,
            };
            string name = $"{row.Skill} level {row.Level} -> {row.SplashSkill} (delay {row.Splash.Delay}, interval {row.Splash.Interval}, fireCount {row.FireCount})";
            if (life <= 0) {
                failures.Add($"{name}: no life");
                continue;
            }
            if (region.NextTick != 1_000) {
                failures.Add($"{name}: first look at {region.NextTick - 1_000} ms, not at once");
            }
            // A region no longer enabled is taken off the field on its next update, so it is not updated again here.
            foreach (long tick in new[] { 1_000, 1_000 + life / 2, 1_000 + life }) {
                SetTick(field, tick);
                if (!region.Enabled) {
                    failures.Add($"{name}: gone at {tick - 1_000} ms of its {life} ms life");
                    break;
                }
                region.Update(tick);
                if (region.Active || region.NextTick != tick + 1) {
                    failures.Add($"{name}: at {tick - 1_000} ms no longer looking (next look {region.NextTick - 1_000} ms)");
                    break;
                }
            }
            SetTick(field, 1_001 + life);
            if (region.Enabled) {
                region.Update(1_001 + life);
            }
            if (region.Enabled) {
                failures.Add($"{name}: alive after its {life} ms life");
            }
        }
        TestContext.Out.WriteLine($"{rows.Count} sensing splash rows, {rows.Select(row => row.SplashSkill).Distinct().Count()} region skills: "
                                  + string.Join(", ", rows.Select(row => row.SplashSkill).Distinct().Order()));
        Assert.That(failures, Is.Empty);
    }
}
