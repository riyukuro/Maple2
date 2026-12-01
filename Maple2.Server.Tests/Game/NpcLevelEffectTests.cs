using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.Database.Storage;
using Maple2.File.Ingest;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// A skill level's own effects (skilldata <level><actionAdditional>, the data pack's level conditionSkill) go on when an
// npc's cast starts, once per cast, as a player's do (MovementState.CastStartEffects).
public class NpcLevelEffectTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_A", "Attack_02_A"];

    private static readonly Maple2.Model.Metadata.BeginCondition Always = BuffAttributeTests.Effect(0, DisabledBuffTests.Property).Condition;

    private static AdditionalEffectMetadata Buff(int id, short level) =>
        BuffAttributeTests.Effect(id, DisabledBuffTests.Property with { DurationTick = 60000 }) with {
            Level = level,
            Dot = new AdditionalEffectMetadataDot(null, null),
        };

    private void Know(params AdditionalEffectMetadata[] effects) {
        object cache = typeof(SkillMetadataStorage).GetField("EffectCache", Any)!.GetValue(Field.SkillMetadata)!;
        foreach (AdditionalEffectMetadata effect in effects) {
            cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(effect.Id, effect.Level), effect]);
        }
    }

    private void Know(SkillMetadata skill) {
        object cache = typeof(MetadataStorage<(int, short), SkillMetadata>).GetField("Cache", Any)!.GetValue(Field.SkillMetadata)!;
        cache.GetType().GetMethod("AddReplace")!.Invoke(cache, [(skill.Id, skill.Level), skill]);
    }

    private static SkillMetadata WithLevelEffects(SkillMetadata skill, short level, params SkillEffectMetadata[] effects) =>
        skill with { Level = level, Data = skill.Data with { Skills = effects } };

    private int[] Held() => npc.Buffs.EnumerateBuffs().Select(buff => buff.Id).OrderBy(id => id).ToArray();

    // Skull Crabby 21000058's 40050011 (KR skilldata: level 1 actionAdditional 50000419 skillTarget 1) puts its
    // defense shell on itself when the cast starts; the cast's second motion does not put it on again.
    [Test]
    public void Cast_PutsTheLevelsEffectsOnTheCaster_OncePerCast() {
        SkillMetadata skill = WithLevelEffects(Skill(40050011, ("Attack_01_A", "p0"), ("Attack_02_A", "p1")), 1,
            new SkillEffectMetadata(0, [new SkillEffectMetadata.Skill(50000419, 1)],
                new SkillEffectMetadataCondition(Always, SkillTargetType.Owner, SkillTargetType.Owner, 1, false), null));
        StartCaster(Rig, skill);
        Know(Buff(50000419, 1));
        Assert.That(Held(), Is.Empty);

        NpcTask task = Cast(40050011);
        Assert.That(Held(), Is.EqualTo(new[] { 50000419 }), "on the cast");
        Assert.That(npc.Buffs.EnumerateBuffs(50000419).Single().Stacks, Is.EqualTo(1));

        npc.MovementState.StateSkillEvent("end");
        Assert.That(task.IsDone, Is.False, "the second motion plays");
        Assert.That(npc.Buffs.EnumerateBuffs(50000419).Single().Stacks, Is.EqualTo(1), "not again on the second motion");
    }

    // The npc's held buffs see its cast (OnSkillCasted) before the cast puts on its own, as a player's do: 60026071
    // (KR: level actionAdditional 60026071, whose eventCondition 7 row casts 60026072) gives 60026072 on the npc's
    // next cast, not on the cast that put it on.
    [Test]
    public void Cast_TellsTheHeldBuffs_NotTheCastsOwn() {
        var onCast = new BeginConditionTarget([], new BeginConditionTarget.EventCondition(EventConditionType.OnSkillCasted, false, [], [], []), [],
            [], [], new Dictionary<MasteryType, int>(), [], []);
        SkillEffectMetadata Gives(int id, Maple2.Model.Metadata.BeginCondition condition) =>
            new(0, [new SkillEffectMetadata.Skill(id, 1)], new SkillEffectMetadataCondition(condition, SkillTargetType.Owner, SkillTargetType.Owner, 1, false), null);
        SkillMetadata skill = WithLevelEffects(Skill(60026071, ("Attack_01_A", "p0")), 1, Gives(60026071, Always));
        StartCaster(Rig, skill);
        Know(Buff(60026071, 1) with { Skills = [Gives(60026072, Always with { Owner = onCast })] }, Buff(60026072, 1));

        NpcTask first = Cast(60026071);
        Assert.That(Held(), Is.EqualTo(new[] { 60026071 }), "the cast's own buff does not see that cast");
        npc.MovementState.StateSkillEvent("end");
        if (!first.IsDone) {
            first.Cancel();
        }

        Cast(60026071);
        Assert.That(Held(), Is.EqualTo(new[] { 60026071, 60026072 }), "the next cast is seen");
    }

    // Every skill level of the data pack with its own effect rows, as the ingest maps them (TriggerSkill.Convert), cast
    // by an npc: each row's effects are on the actor the row names once the cast starts. A row's begin condition is
    // taken as passing (its probability, buff tests and the rest are the condition's own tests, not the cast's); a row
    // whose target is not the caster's side (PetOwner) is counted, not cast. Needs MS2_DATA_FOLDER (the data pack's
    // folder, with Xml.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes them: Assert.Ignore without the data pack.
    [Test]
    public void EveryLevelEffectRowGoesOnWithTheCast() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        var rows = new List<(int Skill, short Level, SkillEffectMetadata[] Effects)>();
        var npcSkills = new HashSet<(int, short)>();
        using (var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"))) {
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            foreach ((int id, string _, SkillData data) in new SkillParser(reader, "en").Parse()) {
                foreach (SkillLevelData level in data.level) {
                    SkillEffectMetadata[] effects = level.conditionSkill.Select(skill => skill.Convert()).Where(effect => effect.Condition != null).ToArray();
                    if (effects.Length > 0) {
                        rows.Add((id, level.value, effects));
                    }
                }
            }
            foreach ((int _, string _, Maple2.File.Parser.Xml.Npc.NpcData data, List<Maple2.File.Parser.Xml.Npc.EffectDummy> _) in new NpcParser(reader, "en").Parse()) {
                for (int i = 0; i < data.skill.ids.Length; i++) {
                    npcSkills.Add((data.skill.ids[i], i < data.skill.levels.Length ? data.skill.levels[i] : (short) 1));
                }
            }
        }
        // Skull Crabby 21000058's 40050011, Turka 23000132's 50101304, 50101307 and 50101308.
        Assert.That(rows.Select(row => (row.Skill, row.Level)), Is.SupersetOf(new (int, short)[] { (40050011, 1), (50101304, 1), (50101307, 1), (50101308, 2) }));

        StartCaster(Rig, Skill(1, ("Attack_01_A", "p0")));
        var failures = new List<string>();
        int cast = 0, conditional = 0, notCaster = 0, npcRows = 0;
        foreach ((int id, short level, SkillEffectMetadata[] effects) in rows) {
            var expected = new List<int>();
            var given = new List<SkillEffectMetadata>();
            foreach (SkillEffectMetadata effect in effects) {
                SkillEffectMetadataCondition condition = effect.Condition!;
                if (condition.Condition is { Probability: < 1 } or { Target: not null } or { Owner: not null } or { Caster: not null }) {
                    conditional++;
                }
                if (condition.Target is not (SkillTargetType.None or SkillTargetType.Owner or SkillTargetType.Target or SkillTargetType.Caster)
                    || condition.Owner is not (SkillTargetType.None or SkillTargetType.Owner or SkillTargetType.Target or SkillTargetType.Caster)) {
                    notCaster++;
                    continue;
                }
                given.Add(effect with { Condition = condition with { Condition = Always } });
                expected.AddRange(effect.Skills.Select(skill => skill.Id));
            }
            if (given.Count == 0) {
                continue;
            }
            if (npcSkills.Contains((id, level))) {
                npcRows++;
            }
            Know(WithLevelEffects(Skill(id, ("Attack_01_A", "p0")), level, given.ToArray()));
            Know(given.SelectMany(effect => effect.Skills).Select(skill => Buff(skill.Id, skill.Level)).ToArray());
            npc.Buffs.Clear();
            try {
                NpcTask task = npc.MovementState.TryCastSkill(id, level, 0, default, 0);
                npc.TaskState.Update(Field.FieldTick);
                int[] held = Held();
                int[] missing = expected.Distinct().Where(effectId => !held.Contains(effectId)).ToArray();
                if (missing.Length > 0) {
                    failures.Add($"{id} level {level}: {string.Join(",", missing)} not on the caster");
                }
                npc.MovementState.StateSkillEvent("end");
                if (!task.IsDone) {
                    task.Cancel();
                }
            } catch (Exception ex) {
                failures.Add($"{id} level {level}: {ex.GetType().Name} {ex.Message}");
            }
            cast++;
        }
        TestContext.Out.WriteLine($"level effect rows: {rows.Count} levels, {cast} cast ({npcRows} on an npc's skill list), "
                                  + $"{conditional} effect rows with a begin condition taken as passing, {notCaster} not on the caster's side");
        Assert.That(failures, Is.Empty);
    }
}
