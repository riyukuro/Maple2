using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.AdditionalEffect;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// Every skill and effect row of the data pack that carries one of the skill rules below, against the skills as the
// ingest maps them (SkillMapper, with the played client when MS2_PLAYED_CLIENT_XML is set). Needs MS2_DATA_FOLDER (the
// data pack's folder, with Xml.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes them: Assert.Ignore without the
// data pack, so CI runs none of it.
[NonParallelizable]
public class SkillRuleDataTests {
    private sealed record Data(
        List<(int Id, SkillData Data)> Skills,
        List<(int Id, AdditionalEffectData Data)> Effects,
        Dictionary<int, StoredSkillMetadata> Mapped,
        Dictionary<(int Id, short Level), AdditionalEffectMetadata> MappedEffects,
        Dictionary<int, (System.Xml.XmlElement Skill, List<(short Value, System.Xml.XmlElement Level)> Levels)> Played,
        Dictionary<(int SkillId, short Level), PlayedClientActionAdditionals.LevelUses> PlayedUses,
        Dictionary<int, PlayedClientAdditionalEffects.Entry> PlayedEffects) {
        public Dictionary<int, (System.Xml.XmlElement Skill, List<(short Value, System.Xml.XmlElement Level)> Levels)>.KeyCollection PlayedIds => Played.Keys;
    }

    private static Data? data;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (data != null) {
            return;
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? enabled = FeatureLevels.PlayedEnabled(played, locale, env, out int _);
                if (enabled != null) {
                    FeatureLocaleFilter.Features = enabled;
                }
            }
            List<(int, SkillData)> skills = new SkillParser(reader, "en").Parse().Select(skill => (skill.Item1, skill.Item3)).ToList();
            List<(int, AdditionalEffectData)> effects = new AdditionalEffectParser(reader).Parse()
                .SelectMany(effect => effect.Item2.Select(level => (effect.Item1, level))).ToList();
            IReadOnlyList<StoredSkillMetadata> mapped = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new SkillMapper(reader, language, played));
            var effectMapper = new AdditionalEffectMapper(reader, played);
            effectMapper.Process();
            System.Xml.XmlElement Select(System.Xml.XmlElement a, System.Xml.XmlElement b) =>
                PlayedNpcStats.SelectFeatureElement(a, b, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale);
            List<System.Xml.XmlDocument> skillFiles = played == null ? [] : played.Files.Where(file => PlayedClientSkills.IsSkillFile(file.Name)).Select(file => played.GetXmlDocument(file)).ToList();
            var playedEffects = played == null ? [] : PlayedClientAdditionalEffects.Read(played.Files
                .Where(file => PlayedClientAdditionalEffects.IsAdditionalFile(file.Name)).Select(file => played.GetXmlDocument(file)), ClientListedRows.Available);
            data = new Data(skills, effects, mapped.ToDictionary(skill => skill.Id),
                effectMapper.Results.ToDictionary(effect => (effect.Id, effect.Level)),
                PlayedClientSkills.SelectSkills(skillFiles, ClientListedRows.Available, Select),
                PlayedClientActionAdditionals.Read(skillFiles, out int _, ClientListedRows.Available, Select), playedEffects);
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // Each attack of the pack by skill, level, motion and attack, with every value a level held under several features
    // gives; and the stored attack at the same place.
    private static IEnumerable<(int Id, short Level, int Motion, int Attack, SkillAttackData Pack)> PackAttacks() {
        foreach ((int id, SkillData skill) in data!.Skills) {
            foreach (SkillLevelData level in skill.level) {
                for (int i = 0; i < level.motion.Count; i++) {
                    for (int j = 0; j < level.motion[i].attack.Count; j++) {
                        yield return (id, level.value, i, j, level.motion[i].attack[j]);
                    }
                }
            }
        }
    }

    private static SkillMetadataAttack? Stored(int id, short level, int motion, int attack) {
        if (!data!.Mapped.TryGetValue(id, out StoredSkillMetadata? skill) || !skill.Levels.TryGetValue(level, out SkillMetadataLevel? stored)
            || motion >= stored.Motions.Length || attack >= stored.Motions[motion].Attacks.Length) {
            return null;
        }
        return stored.Motions[motion].Attacks[attack];
    }

    // checkActivateBuff, which the parser drops: from the pack, and from the played client's row where it gives the level's
    // condition. The played client has it on the two halves of a set that ask for the buff of standing still (90050852);
    // the packs do not.
    [Test]
    public void OnlyEnabledBuffs_AreTheRowsOfTheData() {
        HashSet<int> flagged = data!.MappedEffects.Values.Where(effect => effect.Condition.Owner?.OnlyEnabledBuffs == true).Select(effect => effect.Id).ToHashSet();
        TestContext.Out.WriteLine(string.Join(", ", flagged.Order()));
        Assert.That(flagged, Is.SupersetOf(new[] { 10500292, 11000332, 11000335, 11100291, 11100302 }));
        Assert.That(flagged, Does.Not.Contain(120020213));
        Assert.That(flagged.IsSupersetOf([90050853, 90050855]), Is.EqualTo(data.PlayedEffects.Count > 0));
    }

    // A buff that reads another's switch (hasNotBuffID, or hasBuffID with checkActivateBuff) is switched again when that one
    // is. Two that read each other, or a longer ring, could switch on and off with every update: no ring over all effects.
    [Test]
    public void NoEffectsReadEachOthersSwitchInARing() {
        var reads = new Dictionary<int, HashSet<int>>();
        foreach (AdditionalEffectMetadata effect in data!.MappedEffects.Values) {
            foreach (BeginConditionTarget? test in new[] { effect.Condition.Caster, effect.Condition.Owner, effect.Condition.Target }) {
                IEnumerable<int> ids = (test?.HasNotBuffIds ?? []).Concat(test is { OnlyEnabledBuffs: true } ? test.Buff.Select(buff => buff.Id) : []);
                foreach (int id in ids) {
                    (reads.TryGetValue(effect.Id, out HashSet<int>? found) ? found : reads[effect.Id] = []).Add(id);
                }
            }
        }
        Assert.That(reads, Has.Count.GreaterThan(20));
        // Effects that read nothing still in the set are taken off until none is left; what stays is in a ring or reads one.
        while (reads.Where(pair => !pair.Value.Any(reads.ContainsKey)).Select(pair => pair.Key).ToList() is { Count: > 0 } settled) {
            settled.ForEach(id => reads.Remove(id));
        }
        Assert.That(reads, Is.Empty, string.Join("; ", reads.Select(pair => $"{pair.Key} reads {string.Join(",", pair.Value)}")));
    }

    // Every skill some trigger fires: a skill's or an attack's conditionSkill, an effect's conditionSkill or splashSkill.
    private static HashSet<int> Fired() {
        IEnumerable<TriggerSkill> triggers = data!.Skills.SelectMany(skill => skill.Data.level).SelectMany(level => level.conditionSkill
                .Concat(level.motion.SelectMany(motion => motion.attack).SelectMany(attack => attack.conditionSkill)))
            .Concat(data.Effects.SelectMany(effect => effect.Data.conditionSkill.Concat(effect.Data.splashSkill)));
        return triggers.SelectMany(trigger => trigger.skillID).ToHashSet();
    }

    // Checks each pack attack against its stored attack: the stored value is one the pack gives at that place. With
    // clientWins, the skills the played client has are left to SkillClientFieldsDataTests (the client's value is stored).
    private static List<string> Mismatches<T>(Func<SkillAttackData, T> pack, Func<SkillMetadataAttack, T> stored, out int rows, bool clientWins = false) {
        var failures = new List<string>();
        rows = 0;
        foreach (var group in PackAttacks().GroupBy(row => (row.Id, row.Level, row.Motion, row.Attack))) {
            if (clientWins && data!.PlayedIds.Contains(group.Key.Id)) {
                continue;
            }
            SkillMetadataAttack? attack = Stored(group.Key.Id, group.Key.Level, group.Key.Motion, group.Key.Attack);
            if (attack == null) {
                continue;
            }
            rows++;
            HashSet<T> values = group.Select(row => pack(row.Pack)).ToHashSet();
            if (!values.Contains(stored(attack))) {
                failures.Add($"{group.Key.Id} level {group.Key.Level} motion {group.Key.Motion} attack {group.Key.Attack}: stored {stored(attack)}, the pack's {string.Join("/", values)}");
            }
        }
        return failures;
    }

    private static string Row(SkillEffectMetadata row) => $"{row.Skills[0].Id}/{row.Skills[0].Level} link {row.Skills[0].LinkId} chance {row.Condition!.Condition.Probability:0.####}"
        + $" caster {Test(row.Condition.Condition.Caster)} target {Test(row.Condition.Condition.Target)} on {row.Condition.Target}";

    private static string Test(BeginConditionTarget? test) => test is null or { Buff.Length: 0, HasNotBuffIds.Length: 0 } ? "-"
        : string.Join(",", test.Buff.Select(buff => $"{buff.Id}x{buff.Count}{(buff.Owned ? " own" : "")}").Concat(test.HasNotBuffIds.Select(id => $"not {id}{(test.HasNotBuffOwned ? " own" : "")}")));

    // The played client's <actionAdditional> rows (SkillActionAdditional::Load, skillleveldata.cpp:342): every level and
    // attack stores each of its client rows whose effect level the effect table holds, one row each, with its chance,
    // buff tests, level and linked skill, and no other effect row of the client's effects.
    [Test]
    public void EveryPlayedClientEffectRow_IsStored() {
        if (data!.PlayedUses.Count == 0) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set");
        }
        var failures = new List<string>();
        int rows = 0;
        foreach (((int id, short value), PlayedClientActionAdditionals.LevelUses uses) in data.PlayedUses) {
            if (!data.Mapped.TryGetValue(id, out StoredSkillMetadata? skill) || !skill.Levels.TryGetValue(value, out SkillMetadataLevel? level)) {
                continue;
            }
            void Check(string place, IEnumerable<PlayedClientActionAdditionals.Use> client, SkillEffectMetadata[] stored) {
                PlayedClientActionAdditionals.Use[] held = client.Where(use => data.MappedEffects.ContainsKey((use.EffectId, use.Level))).ToArray();
                rows += held.Length;
                HashSet<int> ids = held.Select(use => use.EffectId).ToHashSet();
                string expected = string.Join("; ", held.Select(PlayedClientActionAdditionals.ToEffect).Select(Row).Order(StringComparer.Ordinal));
                string actual = string.Join("; ", stored.Where(row => row.Splash == null && ids.Contains(row.Skills[0].Id)).Select(Row).Order(StringComparer.Ordinal));
                if (expected != actual) {
                    failures.Add($"{id} level {value} {place}: stored {actual}, the client's {expected}");
                }
            }
            Check("level", uses.Level, level.Skills);
            foreach (((int motion, int attack), PlayedClientActionAdditionals.AttackUses attackUses) in uses.Attacks) {
                if (Stored(id, value, motion, attack) is not { } stored || stored.Point != attackUses.Point) {
                    continue;
                }
                Check($"motion {motion} attack {attack} on hit", attackUses.Uses.Where(use => !use.OnDamage), stored.Skills);
                Check($"motion {motion} attack {attack} on damage", attackUses.Uses.Where(use => use.OnDamage), stored.SkillsOnDamage);
            }
        }
        TestContext.Out.WriteLine($"{rows} client effect rows compared, {failures.Count} places not the client's");
        Assert.That(rows, Is.GreaterThan(0));
        Assert.That(failures.Take(20), Is.Empty);
    }

    // Every level of a data pack effect only the played client has is stored, unless what the ingest does not read
    // leaves it out (AdditionalEffectMapper.LeftOut). Critical Step's 10700181 and 10700182, given by its passive
    // 10700183 at the skill's level, have only their first level in the pack.
    [Test]
    public void EveryPlayedClientLevelOfAPackEffect_IsStored() {
        if (data!.PlayedEffects.Count == 0) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set");
        }
        HashSet<int> packIds = data.Effects.Select(effect => effect.Id).ToHashSet();
        List<string> missing = data.PlayedEffects.Where(entry => packIds.Contains(entry.Key))
            .SelectMany(entry => entry.Value.Rows.Keys.Where(level => !data.MappedEffects.ContainsKey((entry.Key, level))).Select(level => $"{entry.Key} level {level}")).ToList();
        Assert.Multiple(() => {
            Assert.That(missing, Is.Empty);
            Assert.That(data.MappedEffects[(10700181, 5)].Status.SpecialValues, Is.EquivalentTo(new Dictionary<SpecialAttribute, float> { [SpecialAttribute.CriticalRateIgnoreLimit] = 100 }));
            Assert.That(data.MappedEffects[(10400263, 12)].Status.Rates.Values, Is.All.EqualTo(0.19f).Within(1e-4));
        });
    }

    // sensorProperty (Unk_SkillSensor::LoadElement, skillleveldata.cpp:168-181; SkillSensorTests): every level with a
    // sensor shape stores it with its delays, force flag and buff filters, a level without one stores none, and every
    // region that fires only when something enters it and has a sensor in the pack has it stored. A skill the played client
    // gives a sensor has the client's shape, delays, force flag and buff filters on every level. The played client's
    // npc skill 44110061 (basic/sensor, not in the pack) keeps its sensor when the played client is given.
    [Test]
    public void EverySensor_IsStored() {
        var failures = new List<string>();
        int rows = 0;
        var sensing = new HashSet<int>(data!.Skills.SelectMany(skill => skill.Data.level).SelectMany(level => level.conditionSkill
                .Concat(level.motion.SelectMany(motion => motion.attack).SelectMany(attack => attack.conditionSkill)))
            .Where(trigger => trigger.onlySensingActive).SelectMany(trigger => trigger.skillID));
        var sensed = new HashSet<int>();
        foreach (var group in data.Skills.SelectMany(skill => skill.Data.level.Select(level => (skill.Id, Level: level)))
                     .GroupBy(row => (row.Id, row.Level.value))) {
            if (!data.Mapped.TryGetValue(group.Key.Id, out StoredSkillMetadata? skill) || !skill.Levels.TryGetValue(group.Key.value, out SkillMetadataLevel? level)) {
                continue;
            }
            HashSet<string> values = group.Select(row => Pack(row.Level.sensorProperty)).ToHashSet();
            string stored = level.Sensor == null ? "none" : Stored(level.Sensor);
            if (stored != "none") {
                rows++;
                sensed.Add(group.Key.Id);
            }
            if (data.Played.TryGetValue(group.Key.Id, out var client) && PlayedClientSkills.WithSensor(null, client.Skill) is { } sensor) {
                SkillMetadataSensor own = level.Sensor! with {
                    Range = level.Sensor.Range with { IncludeCaster = sensor.Range.IncludeCaster, ApplyTarget = sensor.Range.ApplyTarget, CastTarget = sensor.Range.CastTarget },
                };
                if (own != sensor) {
                    failures.Add($"{group.Key.Id} level {group.Key.value}: stored {stored}, the client's {Stored(sensor)}");
                }
            } else if (!values.Contains(stored)) {
                failures.Add($"{group.Key.Id} level {group.Key.value}: stored {stored}, the pack's {string.Join(" / ", values)}");
            }
        }
        var packSensed = data.Skills.Where(skill => skill.Data.level.Any(level => Pack(level.sensorProperty) != "none")).Select(skill => skill.Id).ToHashSet();
        TestContext.Out.WriteLine($"{rows} stored sensors on {sensed.Count} skills; sensing regions with one: "
                                  + string.Join(", ", packSensed.Where(sensing.Contains).Order()));
        Assert.Multiple(() => {
            Assert.That(rows, Is.GreaterThan(0));
            Assert.That(failures, Is.Empty);
            Assert.That(packSensed.Where(sensing.Contains).Where(id => !sensed.Contains(id)), Is.Empty, "sensing regions without their sensor");
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML")) && data.Mapped.TryGetValue(44110061, out StoredSkillMetadata? npc)) {
                Assert.That(npc.Levels.Values.Select(level => level.Sensor), Has.Some.Not.Null, "44110061 from the played client");
            }
        });
    }

    private static readonly HashSet<string> Shapes = ["box", "cylinder", "circle", "frustum", "hole_cylinder"];

    private static string Pack(RegionSkill? sensor) => sensor == null || !Shapes.Contains(sensor.rangeType) ? "none"
        : $"{sensor.distance}x{sensor.height} kind {sensor.applyTarget} caster {sensor.includeCaster} start {sensor.sensorStartDelay} splash {sensor.sensorSplashStartDelay}"
          + $" force {sensor.sensorForceInvokeByInterval} buff {sensor.targetHasBuffID} owner {sensor.targetHasBuffID != 0 && sensor.targetHasBuffOwner} not {sensor.targetHasNotBuffID}";

    private static string Stored(SkillMetadataSensor sensor) =>
        $"{sensor.Range.Distance}x{sensor.Range.Height} kind {(int) sensor.Range.ApplyTarget} caster {(int) sensor.Range.IncludeCaster} start {sensor.StartDelay}"
        + $" splash {sensor.SplashStartDelay} force {sensor.ForceInvokeByInterval} buff {sensor.Range.Select?.BuffId ?? 0}"
        + $" owner {sensor.Range.Select?.BuffFromCaster ?? false} not {sensor.Range.HasNotBuffId}";

    // damageEventDisable (skillattackdata.cpp:290; HitRuleTests): every attack row keeps it, and every skill
    // with such a hit is one a trigger fires (a proc or a region), never one cast on its own.
    [Test]
    public void EveryDamageEventDisableHit_IsStoredAndFiredByATrigger() {
        var flagged = PackAttacks().Where(row => row.Pack.damageProperty.damageEventDisable).ToList();
        TestContext.Out.WriteLine($"{flagged.Count} attack rows on {string.Join(", ", flagged.Select(row => row.Id).Distinct())}");
        Assert.That(flagged, Is.Not.Empty);
        List<string> failures = Mismatches(attack => attack.damageProperty.damageEventDisable, attack => attack.Damage.DamageEventDisable, out int rows);
        HashSet<int> fired = Fired();
        Assert.Multiple(() => {
            Assert.That(failures, Is.Empty, $"of {rows} stored attacks");
            Assert.That(flagged.Select(row => row.Id).Distinct().Where(id => !fired.Contains(id)), Is.Empty, "not fired by a trigger");
            Assert.That(data!.Mapped.Values.SelectMany(skill => skill.Levels.Values).SelectMany(level => level.Motions)
                .SelectMany(motion => motion.Attacks).Count(attack => attack.Damage.DamageEventDisable), Is.GreaterThan(0));
        });
    }

    // releaseObjectWeaponOnHit (skillattackdata.cpp:587, 1 when not given; HitRuleTests): every attack row with 0 keeps
    // the target's object weapon, every other row lets it go. A skill the played client has stores the client's row
    // (SkillClientFieldsDataTests).
    [Test]
    public void EveryReleaseObjectWeaponOnHitRow_IsStored() {
        var values = PackAttacks().GroupBy(row => row.Pack.releaseObjectWeaponOnHit).ToDictionary(group => group.Key, group => group.Count());
        TestContext.Out.WriteLine("attack rows by releaseObjectWeaponOnHit: " + string.Join(", ", values.OrderBy(value => value.Key).Select(value => $"{value.Key}: {value.Value}")));
        Assert.That(values.Keys, Does.Contain(0).And.Contain(1));
        List<string> failures = Mismatches(attack => attack.releaseObjectWeaponOnHit == 0, attack => attack.KeepObjectWeaponOnHit, out int rows, clientWins: true);
        Assert.That(failures, Is.Empty, $"of {rows} stored attacks");
    }

    // BasicProperty itemSlotDisable (additionalactionadditional.cpp:1086; SkillCastRulesTests): every effect level keeps
    // its slot, so the cast check skips the hands the client skips (skillslot.cpp:3285-3293).
    [Test]
    public void EveryItemSlotDisableRow_IsStored() {
        var flagged = data!.Effects.Where(effect => effect.Data.BasicProperty.itemSlotDisable is { Length: > 0 }).ToList();
        TestContext.Out.WriteLine("effect levels with itemSlotDisable: " + string.Join(", ", flagged.Select(effect =>
            $"{effect.Id} level {effect.Data.BasicProperty.level} slot {string.Join("/", effect.Data.BasicProperty.itemSlotDisable)}")));
        Assert.That(flagged, Is.Not.Empty);
        Assert.That(flagged.Where(effect => effect.Data.BasicProperty.itemSlotDisable.Length > 1).Select(effect => effect.Id), Is.Empty, "more than one slot");
        var failures = new List<string>();
        foreach ((int id, AdditionalEffectData effect) in data.Effects) {
            if (!data.MappedEffects.TryGetValue((id, effect.BasicProperty.level), out AdditionalEffectMetadata? stored)) {
                continue;
            }
            int slot = effect.BasicProperty.itemSlotDisable is { Length: > 0 } slots ? slots[0] : 0;
            if (stored.Property.ItemSlotDisable != slot) {
                failures.Add($"{id} level {effect.BasicProperty.level}: stored {stored.Property.ItemSlotDisable}, the pack's {slot}");
            }
        }
        Assert.That(failures, Is.Empty);
    }

    // arrowProperty rayPhysxTest (skillattackdata.cpp:99-121; SkillAttackHitTests): every attack row keeps it, so the server
    // tests a region hit's line of sight wherever the client does (magicdata.cpp:1781-1799).
    [Test]
    public void EveryRayPhysxTestRow_IsStored() {
        var flagged = PackAttacks().Where(row => row.Pack.arrowProperty.rayPhysxTest).ToList();
        TestContext.Out.WriteLine($"{flagged.Count} attack rows with rayPhysxTest on {flagged.Select(row => row.Id).Distinct().Count()} skills");
        Assert.That(flagged, Is.Not.Empty);
        List<string> failures = Mismatches(attack => attack.arrowProperty.rayPhysxTest, attack => attack.Arrow.RayPhysXTest, out int rows);
        Assert.That(failures, Is.Empty, $"of {rows} stored attacks");
    }

    // kinds disableWater (SkillData::Load, skilloverlapcompare.cpp:848; SkillGateWatchTests): every skill keeps it, so a
    // cast the client would refuse on water (mypc.cpp:2492) is logged with the gate switch on. A skill whose only basic
    // is under a feature this parse leaves out (10500065 under JobChange_01) is not compared; its stored value is listed.
    // A skill the played client has stores the client's value (SkillClientFieldsDataTests).
    [Test]
    public void EveryDisableWaterSkill_IsStored() {
        var failures = new List<string>();
        var unread = new List<int>();
        int rows = 0;
        foreach (var group in data!.Skills.GroupBy(skill => skill.Id)) {
            if (!data.Mapped.TryGetValue(group.Key, out StoredSkillMetadata? stored) || data.PlayedIds.Contains(group.Key)) {
                continue;
            }
            if (group.All(skill => skill.Data.basic == null)) {
                unread.Add(group.Key);
                continue;
            }
            rows++;
            HashSet<bool> values = group.Where(skill => skill.Data.basic != null).Select(skill => skill.Data.basic.kinds.disableWater).ToHashSet();
            if (!values.Contains(stored.Property.DisableWater)) {
                failures.Add($"{group.Key}: stored {stored.Property.DisableWater}, the pack's {string.Join("/", values)}");
            }
        }
        List<int> flagged = data.Skills.Where(skill => skill.Data.basic?.kinds.disableWater == true).Select(skill => skill.Id).Distinct().Order().ToList();
        TestContext.Out.WriteLine($"disableWater skills: {string.Join(", ", flagged)}; stored with it: "
            + string.Join(", ", data.Mapped.Values.Where(skill => skill.Property.DisableWater).Select(skill => skill.Id).Order())
            + $"; {unread.Count} stored skills without a basic in this parse, with it: "
            + string.Join(", ", unread.Where(id => data.Mapped[id].Property.DisableWater)));
        Assert.That(flagged, Is.Not.Empty);
        Assert.That(failures, Is.Empty, $"of {rows} stored skills");
    }
}
