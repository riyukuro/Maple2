using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using M2dXmlGenerator;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.AdditionalEffect;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Tests.Game;
using Maple2.Tools;
using Microsoft.EntityFrameworkCore;

namespace Maple2.Server.Tests.Ingest;

// Every additional effect level of the data pack with a delayTick and a cancel (<CancelEffectProperty>) or a stack
// change (<ModifyOverlapCountProperty>), its rows as the ingest maps them, put on a player who holds the buffs it
// names: nothing is taken or changed before the delay is over, and once it is the named buffs are gone or have their
// stacks changed (BuffManager.SetUpdates, Buff.Update). Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d),
// LOCALE and MS2_FEATURE_ENV as the ingest takes them: the test calls Assert.Ignore without the data pack.
[NonParallelizable]
public class DelayedUpdateDataTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long Start = 1000;
    private const int Stacks = 5;
    // The held buff of a cancelled category: an id no effect has.
    private const int CategoryBuff = 999_000_000;

    private sealed record Row(int Id, short Level, int Delay, int Duration, int Interval, AdditionalEffectMetadataUpdate Update, AdditionalEffectMetadataModifyOverlapCount[] Overlap);

    private static List<Row> Rows() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        MethodInfo update = typeof(AdditionalEffectMapper).GetMethod("Convert", BindingFlags.Static | BindingFlags.NonPublic, [typeof(AdditionalEffectData)])!;
        var rows = new List<Row>();
        using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
        Filter.Load(reader, locale, env);
        FeatureLevels.Apply();
        foreach ((int id, IList<AdditionalEffectData> datas) in new AdditionalEffectParser(reader).Parse()) {
            foreach (AdditionalEffectData data in datas) {
                if (data.BasicProperty.delayTick <= 0) {
                    continue;
                }
                var mapped = (AdditionalEffectMetadataUpdate) update.Invoke(null, [data])!;
                // As the mapper reads them (AdditionalEffectMapper.Map).
                AdditionalEffectMetadataModifyOverlapCount[] overlap = data.ModifyOverlapCountProperty == null! ? [] : data.ModifyOverlapCountProperty.effectCodes
                    .Zip(data.ModifyOverlapCountProperty.offsetCounts)
                    .Select(tuple => new AdditionalEffectMetadataModifyOverlapCount(tuple.First, tuple.Second))
                    .ToArray();
                if (mapped.Cancel == null && overlap.Length == 0) {
                    continue;
                }
                rows.Add(new Row(id, data.BasicProperty.level, data.BasicProperty.delayTick, data.BasicProperty.durationTick, data.BasicProperty.intervalTick, mapped, overlap));
            }
        }
        return rows;
    }

    [Test]
    public void EveryDelayedCancelAndStackChangeWaitsForItsDelay() {
        List<Row> rows = Rows();
        Assert.That(rows, Is.Not.Empty, "the data pack holds delayed cancels (Taunting Feint 11000284)");

        var test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = test.Session.Field!;
        FieldPlayer player = test.Session.Player;
        BuffManager buffs = player.Buffs;
        var skills = new SkillMetadataStorage(new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(skills)!;
        MethodInfo addReplace = cache.GetType().GetMethod("AddReplace")!;
        typeof(FieldManager).GetField("<SkillMetadata>k__BackingField", Any)!.SetValue(field, skills);
        typeof(FieldManager).GetField(nameof(FieldManager.FieldActor), Any)!.SetValue(field, new FieldActor(field, 99, field.Metadata, null!));
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, field);
        AdditionalEffectMetadataProperty held = DisabledBuffTests.Property with { DurationTick = 600_000, MaxCount = 1000, ResetCondition = BuffResetCondition.Reset2 };
        void Know(AdditionalEffectMetadata effect) => addReplace.Invoke(cache, [(effect.Id, effect.Level), effect]);

        var failures = new List<string>();
        int cancels = 0, changes = 0;
        foreach (Row row in rows) {
            foreach (Buff buff in buffs.EnumerateBuffs().ToList()) {
                buffs.Remove(buff.Id, buff.Caster.ObjectId);
            }
            // The named buffs, held from before at 5 stacks; the row's own id is never its own target.
            int[] cancelIds = row.Update.Cancel?.Ids.Where(id => id != row.Id).Distinct().ToArray() ?? [];
            BuffCategory[] categories = row.Update.Cancel?.Categories.Distinct().ToArray() ?? [];
            var stackIds = row.Overlap.Where(change => change.Id != row.Id && !cancelIds.Contains(change.Id)).GroupBy(change => change.Id)
                .ToDictionary(group => group.Key, group => group.Sum(change => change.OffsetCount));
            var targets = new List<(int Id, BuffCategory Category)>();
            targets.AddRange(cancelIds.Select(id => (id, BuffCategory.None)));
            targets.AddRange(categories.Select((category, i) => (CategoryBuff + i, category)));
            targets.AddRange(stackIds.Keys.Select(id => (id, BuffCategory.None)));
            foreach ((int id, BuffCategory category) in targets) {
                Know(BuffAttributeTests.Effect(id, held with { Category = category }) with { Dot = new AdditionalEffectMetadataDot(null, null) });
                buffs.AddBuff(player, player, id, 1, Start, stacks: Stacks);
            }
            // The level's own duration and interval: 17 KR levels last shorter than their delay (Taunting Feint's 11000284:
            // 1000 ms, delay 1600) and are held until their first proc, at the delay.
            AdditionalEffectMetadata effect = BuffAttributeTests.Effect(row.Id, DisabledBuffTests.Property with { DurationTick = row.Duration, IntervalTick = row.Interval, DelayTick = row.Delay }) with {
                Level = 1,
                Dot = new AdditionalEffectMetadataDot(null, null),
                Update = row.Update with { ImmuneIds = [], ImmuneCategories = [], ResetCooldown = [], Duration = [], RemoveRecharge = null },
                ModifyOverlapCount = row.Overlap,
            };
            Know(effect);
            string name = $"{row.Id} level {row.Level} (delay {row.Delay}, duration {row.Duration}, interval {row.Interval})";
            if (targets.Count == 0) {
                continue;
            }
            buffs.AddBuff(player, player, row.Id, 1, Start);

            string Before(string when) {
                var wrong = targets.Where(target => buffs.EnumerateBuffs(target.Id).SingleOrDefault()?.Stacks != Stacks).Select(target => target.Id).ToList();
                return wrong.Count == 0 ? "" : $"{name}: {string.Join(",", wrong)} taken or changed {when}";
            }
            string onAdd = Before("on the add");
            buffs.Update(Start + row.Delay - 1);
            string during = Before("during the delay");
            buffs.Update(Start + row.Delay);
            buffs.Update(Start + row.Delay + 1);
            var after = new List<string>();
            foreach ((int id, BuffCategory _) in targets) {
                Buff? buff = buffs.EnumerateBuffs(id).SingleOrDefault();
                if (!stackIds.TryGetValue(id, out int offset)) {
                    cancels++;
                    if (buff != null) {
                        after.Add($"{id} still held");
                    }
                    continue;
                }
                changes++;
                int expected = Math.Min(Stacks + offset, held.MaxCount);
                if (expected <= 0 ? buff != null : buff?.Stacks != expected) {
                    after.Add($"{id} at {buff?.Stacks.ToString() ?? "none"}, not {Math.Max(0, expected)}");
                }
            }
            failures.AddRange(new[] { onAdd, during }.Where(text => text.Length > 0));
            if (after.Count > 0) {
                failures.Add($"{name}: once the delay is over {string.Join("; ", after)}");
            }
        }
        TestContext.Out.WriteLine($"delayed update rows: {rows.Count} levels, {cancels} cancelled buffs, {changes} stack changes");
        Assert.That(failures, Is.Empty, string.Join("\n", failures.Take(40)));
    }
}
