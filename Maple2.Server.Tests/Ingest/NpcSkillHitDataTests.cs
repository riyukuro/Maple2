using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Tests.Game;
using NUnit.Framework;

namespace Maple2.Server.Tests.Ingest;

// Every damaging attack of every npc's skills, as the ingest maps the npcs and skills, hits a knight of the npc's level
// (defense and resistances of userStat) for more than the least hit, 1, unless the same attack of the npc's higher
// attack deals 1 too (rates down to 0.001, training dummies of attack 1). An attack's hit takes its own type, which in
// many npc skills is not the skill's, and an attack of neither type hits with the npc's higher attack. Npcs of no
// attack (pets, whose attack is their owner's, and objects) and friendly npcs, which hit no player, are left out.
// Needs MS2_DATA_FOLDER (Xml.m2d, Server.m2d), LOCALE and MS2_FEATURE_ENV as the ingest takes them, and
// MS2_PLAYED_CLIENT_XML when the ingest has a played client: Assert.Ignore without the data pack, so CI runs none of it.
[NonParallelizable]
public class NpcSkillHitDataTests : NpcHitFixture {
    private sealed record Data(
        List<NpcMetadata> Npcs,
        Dictionary<int, StoredSkillMetadata> Skills,
        SortedDictionary<short, (long Defense, long PhysicalRes, long MagicalRes)> Knight);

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
            string? playedFile = played == null ? null : playedPath;
            IReadOnlyList<StoredSkillMetadata> skills = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedFile,
                language => new SkillMapper(reader, language, played));
            IReadOnlyList<NpcMetadata> npcs = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), playedFile,
                language => new NpcMapper(reader, language, played));
            var knight = new SortedDictionary<short, (long, long, long)>();
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            foreach ((short level, var stat) in new ServerTableParser(server).ParseUserStat10()) {
                knight[level] = ((long) stat.ndd, (long) stat.par, (long) stat.mar);
            }
            data = new Data(npcs.ToList(), skills.ToDictionary(skill => skill.Id), knight);
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // Hostile npcs of physical skills (physical by the skill and by each attack) that have a magical attack only, of 9440
    // to 401037, and a physical one of 0 or 1: their hits deal 1 whichever type they take. Open, the data's.
    private static readonly HashSet<int> PhysicalSkillsMagicalAttack = [21440021, 21440022, 24000204, 24000205, 24000206];

    [Test]
    public void EveryNpcAttackHitsAKnightOfItsLevelForMoreThanOne() {
        FieldNpc npc = Spawn(1);
        short lowest = data!.Knight.Keys.First(), highest = data.Knight.Keys.Last();
        int checkedAttacks = 0, weak = 0;
        var floored = new List<string>();
        foreach (NpcMetadata metadata in data.Npcs) {
            long pap = metadata.Stat.Stats.GetValueOrDefault(BasicAttribute.PhysicalAtk);
            long map = metadata.Stat.Stats.GetValueOrDefault(BasicAttribute.MagicalAtk);
            if (pap <= 0 && map <= 0 || metadata.Basic.Friendly != 0 || PhysicalSkillsMagicalAttack.Contains(metadata.Id)) {
                continue;
            }
            Set(npc.Stats.Values, BasicAttribute.PhysicalAtk, pap);
            Set(npc.Stats.Values, BasicAttribute.MagicalAtk, map);
            (long defense, long physicalRes, long magicalRes) = data.Knight[Math.Clamp(metadata.Basic.Level, lowest, highest)];
            FieldPlayer knight = Knight(defense, physicalRes, magicalRes);

            foreach (NpcMetadataSkill.Entry entry in metadata.Skill.Entries) {
                if (!data.Skills.TryGetValue(entry.Id, out StoredSkillMetadata? stored)
                    || !stored.Levels.TryGetValue(entry.Level, out SkillMetadataLevel? level)) {
                    continue;
                }
                var skill = new SkillMetadata(stored.Id, entry.Level, stored.Name, stored.Property, stored.State, level);
                for (int m = 0; m < level.Motions.Length; m++) {
                    for (int a = 0; a < level.Motions[m].Attacks.Length; a++) {
                        SkillMetadataAttack attack = level.Motions[m].Attacks[a];
                        SkillMetadataDamage damage = attack.Damage;
                        if (damage.Rate <= 0 || damage.IsConstDamage || damage.DamageByTargetMaxHp > 0
                            || damage.ConstDamageByTargetHp > 0 || damage.ConstDamageByTargetSp > 0) {
                            continue;
                        }
                        DamagePropertyRecord property = new DamageRecord(skill, attack).Properties;
                        DamagePropertyRecord hit = new() {
                            CanCrit = false,
                            Element = property.Element,
                            SkillId = property.SkillId,
                            SkillGroup = property.SkillGroup,
                            RangeType = property.RangeType,
                            AttackType = property.AttackType,
                            CompulsionTypes = property.CompulsionTypes,
                            Rate = property.Rate,
                            Value = property.Value,
                            SuperArmorBreak = true,
                        };
                        checkedAttacks++;
                        (long least, _) = Hits(npc, knight, hit, 4);
                        if (least > 1) {
                            continue;
                        }
                        // An attack whose type takes the npc's higher (or equal) attack is weak by its rate and the npc's
                        // attack, not by its type; comparing two random hit draws of the same attack (npc 29000202, pap
                        // and map 41) would pick one at random. Else the same attack of the npc's higher attack: when it
                        // deals 1 too, the hit is weak by its rate and the npc's attack (rates down to 0.001, training
                        // dummies of attack 1), not by its type.
                        bool lowerAttack = property.AttackType switch {
                            AttackType.Physical => pap < map,
                            AttackType.Magic => map < pap,
                            AttackType.None => false,
                            _ => true,
                        };
                        DamagePropertyRecord higher = new() {
                            CanCrit = false, Element = hit.Element, RangeType = hit.RangeType, Rate = hit.Rate, Value = hit.Value,
                            SuperArmorBreak = true, AttackType = pap >= map ? AttackType.Physical : AttackType.Magic,
                        };
                        if (!lowerAttack || Hits(npc, knight, higher, 4).Min <= 1) {
                            weak++;
                            continue;
                        }
                        floored.Add($"npc {metadata.Id} lv {metadata.Basic.Level} (pap {pap}, map {map}) skill {entry.Id} lv {entry.Level} "
                            + $"({stored.Property.AttackType}) motion {m} attack {a}: {property.AttackType}, rate {property.Rate} -> {least}");
                    }
                }
            }
        }
        TestContext.Out.WriteLine($"{checkedAttacks} npc attacks checked, {weak} weak by their rate and attack, {floored.Count} floored by their type");
        foreach (string line in floored) {
            TestContext.Out.WriteLine(line);
        }
        Assert.That(checkedAttacks, Is.GreaterThan(1000));
        Assert.That(floored, Is.Empty);
    }
}
