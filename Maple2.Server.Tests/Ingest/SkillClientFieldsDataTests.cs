using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.IO.Crypto.Common;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The skill basic and attack values the played client reads (SkillData::Load, commonfiles/skilloverlapcompare.cpp:
// 815-873; SkillAttackData::Load, commonfiles/skillattackdata.cpp:574-600) against the skills as the ingest maps them
// (SkillMapper). Where the played client has a data pack skill, every stored basic value it reads is the client's;
// where it has the level with the same motions, every stored attack value it reads is the client attack's at that
// place (the target count: the client's where it is not 0, PlayedClientSkills.WithTargetCount). Without a played
// client the stored values are the data pack's. Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d), LOCALE
// and MS2_FEATURE_ENV as the ingest takes them, and MS2_PLAYED_CLIENT_XML for the client side: Assert.Ignore without
// the data pack, so CI runs none of it. It reads the client's values with the same readers the mapper uses
// (PlayedClientSkills), so it cannot catch a wrong reader default; those defaults are pinned against the client's
// SkillData constructor in PlayedClientSkillDefaultsTests.
[NonParallelizable]
public class SkillClientFieldsDataTests {
    private sealed record Data(
        List<(int Id, SkillData Data)> Skills,
        Dictionary<int, StoredSkillMetadata> Mapped,
        Dictionary<int, (XmlElement Skill, List<(short Value, XmlElement Level)> Levels)>? Played,
        Dictionary<int, HashSet<(int Element, int AttackType, int CooldownGroup)>> PackBasics);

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
            // The mapper's own count lines (the per-field ones among them), shown with the results; none where an
            // earlier fixture of the run mapped the same rows.
            TextWriter console = Console.Out;
            var mapperLog = new StringWriter();
            IReadOnlyList<StoredSkillMetadata> mapped;
            try {
                Console.SetOut(mapperLog);
                mapped = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                    language => new SkillMapper(reader, language, played));
            } finally {
                Console.SetOut(console);
            }
            foreach (string line in mapperLog.ToString().Split('\n').Where(line => line.StartsWith("Skill", StringComparison.Ordinal))) {
                TestContext.Progress.WriteLine($"mapper: {line.TrimEnd()}");
            }
            var playedSkills = played == null ? null : PlayedClientSkills.SelectSkills(played.Files
                .Where(file => PlayedClientSkills.IsSkillFile(file.Name)).Select(file => played.GetXmlDocument(file)),
                ClientListedRows.Available, (a, b) => PlayedNpcStats.SelectFeatureElement(a, b, feature => FeatureLocaleFilter.Features.GetValueOrDefault(feature), FeatureLocaleFilter.Locale));
            data = new Data(skills, mapped.ToDictionary(skill => skill.Id), playedSkills, PackBasics(reader));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    // Every <basic> of each data pack skill file, whichever feature it is for: a skill can have one per feature, and
    // the ingest keeps the one of the features on.
    private static Dictionary<int, HashSet<(int, int, int)>> PackBasics(M2dReader reader) {
        var basics = new Dictionary<int, HashSet<(int, int, int)>>();
        foreach (PackFileEntry file in reader.Files.Where(file => file.Name.StartsWith("skill/", StringComparison.OrdinalIgnoreCase))) {
            if (!int.TryParse(Path.GetFileNameWithoutExtension(file.Name), out int id)) {
                continue;
            }
            XmlDocument document = reader.GetXmlDocument(file);
            foreach (XmlElement basic in document.SelectNodes("ms2/basic")!.OfType<XmlElement>()) {
                int Attribute(string child, string name) =>
                    basic.SelectSingleNode(child) is XmlElement element && int.TryParse(element.GetAttribute(name), out int value) ? value : 0;
                if (!basics.TryGetValue(id, out HashSet<(int, int, int)>? values)) {
                    basics[id] = values = [];
                }
                values.Add((Attribute("kinds", "element"), Attribute("ui", "attackType"), Attribute("stateAttr", "cooldownGroupID")));
            }
        }
        return basics;
    }

    // The basic attacks the GMS2 trees list, with the skill cast in a jump (SkillCastRules.IsNormalAttackCast).
    [TestCase(1000001, 1000011)]
    [TestCase(1200001, 1200011)]
    public void ABasicAttack_NamesItsJumpSkill(int skillId, int jumpSkillId) {
        Assert.That(data!.Mapped[skillId].Property.JumpSkillId, Is.EqualTo(jumpSkillId));
    }

    // The fields compared, by the client's attribute name: the stored value and the client's, as text.
    private static IEnumerable<(string Field, string Stored, string Client)> BasicFields(StoredSkillMetadata stored, SkillMetadataProperty property, SkillMetadataState state) {
        yield return ("kinds rangeType", $"{stored.Property.RangeType}", $"{property.RangeType}");
        yield return ("ui attackType", $"{stored.Property.AttackType}", $"{property.AttackType}");
        yield return ("kinds element", $"{stored.Property.Element}", $"{property.Element}");
        yield return ("kinds continue", $"{stored.Property.ContinueSkill}", $"{property.ContinueSkill}");
        yield return ("kinds immediateActive", $"{stored.Property.ImmediateActive}", $"{property.ImmediateActive}");
        yield return ("kinds unrideOnUse", $"{stored.Property.UnrideOnUse}", $"{property.UnrideOnUse}");
        yield return ("kinds releaseObjectWeapon", $"{stored.Property.ReleaseObjectWeapon}", $"{property.ReleaseObjectWeapon}");
        yield return ("kinds groupIDs", $"{stored.Property.SkillGroup}", $"{property.SkillGroup}");
        yield return ("kinds disableWater", $"{stored.Property.DisableWater}", $"{property.DisableWater}");
        yield return ("basic mainType", $"{stored.Property.MainType}", $"{property.MainType}");
        yield return ("stateAttr battle", $"{stored.State.InBattle}", $"{state.InBattle}");
        yield return ("stateAttr superArmor", $"{stored.State.SuperArmor}", $"{state.SuperArmor}");
        yield return ("stateAttr useInGameTime", $"{stored.State.UseInGameTime}", $"{state.UseInGameTime}");
        yield return ("stateAttr cooldownGroupID", $"{stored.State.CooldownGroupId}", $"{state.CooldownGroupId}");
        yield return ("stateAttr ignoreReduceCooldown", $"{stored.State.IgnoreReduceCooldown}", $"{state.IgnoreReduceCooldown}");
        yield return ("stateAttr rechargeMaxCount", $"{stored.State.RechargeMaxCount}", $"{state.RechargeMaxCount}");
        yield return ("stateAttr clearCooldownFromPVPZone", $"{stored.State.ClearCooldownOnPvpZone}", $"{state.ClearCooldownOnPvpZone}");
        yield return ("stateAttr superArmorApplyFieldType", $"{stored.State.SuperArmorApplyField}", $"{state.SuperArmorApplyField}");
        yield return ("stateAttr splashMaxCount", $"{stored.State.SplashMaxCount}", $"{state.SplashMaxCount}");
    }

    private static IEnumerable<(string Field, string Stored, string Client)> AttackFields(SkillMetadataAttack stored, SkillMetadataAttack client) {
        long cubeMagicPath = client.CubeMagicPathId == int.MaxValue ? 9000073111 : client.CubeMagicPathId;
        yield return ("attack point", stored.Point, client.Point);
        yield return ("attack pointGroupID", $"{stored.PointGroup}", $"{client.PointGroup}");
        yield return ("attack targetCount", $"{stored.TargetCount}", $"{PlayedClientSkills.WithTargetCount(stored.TargetCount, client.TargetCount)}");
        yield return ("attack magicPathID", $"{stored.MagicPathId}", $"{client.MagicPathId}");
        yield return ("attack cubeMagicPathID", $"{stored.CubeMagicPathId}", $"{cubeMagicPath}");
        yield return ("attack hitImmuneBreak", $"{stored.HitImmuneBreak}", $"{client.HitImmuneBreak}");
        yield return ("attack brokenOffence", $"{stored.BrokenOffence}", $"{client.BrokenOffence}");
        yield return ("attack compulsionType", string.Join(",", stored.CompulsionTypes), string.Join(",", client.CompulsionTypes));
        yield return ("attack grabTargetType", $"{stored.GrabTargetType}", $"{client.GrabTargetType}");
        yield return ("attack direction", $"{stored.Direction}", $"{client.Direction}");
        yield return ("attack releaseObjectWeaponOnHit", $"{stored.KeepObjectWeaponOnHit}", $"{client.KeepObjectWeaponOnHit}");
        yield return ("attack attacktype", $"{stored.AttackType}", $"{client.AttackType}");
        yield return ("attack attackMethodType", $"{stored.AttackMethodType}", $"{client.AttackMethodType}");
        yield return ("attack unrideOnHit", $"{stored.UnrideOnHit}", $"{client.UnrideOnHit}");
        yield return ("attack splashes", Splashes(stored), Splashes(client));
        yield return ("attack damageByTargetMaxHP", $"{stored.Damage.DamageByTargetMaxHp}", $"{client.Damage.DamageByTargetMaxHp}");
    }

    // The splashes an attack fires: each row's skills and levels, fire count, delay and interval.
    private static string Splashes(SkillMetadataAttack attack) => string.Join("; ", attack.Skills.Where(row => row.Splash != null)
        .Select(row => $"{string.Join(",", row.Skills.Select(skill => $"{skill.Id}/{skill.Level}"))} x{row.FireCount} {row.Splash!.Delay}+{row.Splash.Interval}")
        .Order(StringComparer.Ordinal));

    // Every data pack skill the played client has: its stored basic values and the stored attacks of each client level
    // with the same motions are the client's. 11000146 (cooldown group 11000141, compulsion 1,2, broken offence 1) and
    // 10700211 (element 5) are among them.
    [Test]
    public void EveryClientSkillField_IsTheClients() {
        if (data!.Played == null) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is not set");
        }
        var failures = new Dictionary<string, List<string>>();
        var compared = new Dictionary<string, int>();
        void Check(string where, IEnumerable<(string Field, string Stored, string Client)> fields) {
            foreach ((string field, string stored, string client) in fields) {
                compared[field] = compared.GetValueOrDefault(field) + 1;
                if (stored != client) {
                    if (!failures.TryGetValue(field, out List<string>? list)) failures[field] = list = [];
                    list.Add($"{where}: stored {stored}, client {client}");
                }
            }
        }
        int skills = 0, attacks = 0;
        foreach (int id in data.Skills.Select(skill => skill.Id).Distinct().Order()) {
            if (!data.Mapped.TryGetValue(id, out StoredSkillMetadata? stored) || !data.Played.TryGetValue(id, out var client)) {
                continue;
            }
            skills++;
            Check($"{id}", BasicFields(stored, PlayedClientSkills.BuildProperty(client.Skill, stored.Property.MaxLevel), PlayedClientSkills.BuildState(id, client.Skill)));
            foreach ((short value, XmlElement level) in client.Levels) {
                if (!stored.Levels.TryGetValue(value, out SkillMetadataLevel? storedLevel)) {
                    continue;
                }
                XmlElement[] motions = level.ChildNodes.OfType<XmlElement>().Where(node => node.Name == "motion").ToArray();
                if (motions.Length != storedLevel.Motions.Length) {
                    continue;
                }
                for (int m = 0; m < motions.Length; m++) {
                    XmlElement[] rows = motions[m].ChildNodes.OfType<XmlElement>().Where(node => node.Name == "attack").ToArray();
                    SkillMetadataAttack[] storedAttacks = storedLevel.Motions[m].Attacks;
                    if (rows.Length != storedAttacks.Length) {
                        if (!failures.TryGetValue("attack count", out List<string>? list)) failures["attack count"] = list = [];
                        list.Add($"{id} level {value} motion {m}: stored {storedAttacks.Length}, client {rows.Length}");
                        continue;
                    }
                    for (int a = 0; a < rows.Length; a++) {
                        attacks++;
                        Check($"{id} level {value} motion {m} attack {a}", AttackFields(storedAttacks[a], PlayedClientSkills.BuildAttack(rows[a])));
                    }
                }
            }
        }
        TestContext.Out.WriteLine($"{skills} data pack skills the played client has, {attacks} attacks compared");
        foreach ((string field, int count) in compared.OrderBy(entry => entry.Key, StringComparer.Ordinal)) {
            List<string> list = failures.GetValueOrDefault(field) ?? [];
            TestContext.Out.WriteLine($"{field}: {count} compared, {list.Count} not the client's" + (list.Count > 0 ? $" ({string.Join("; ", list.Take(5))})" : ""));
        }
        Assert.That(skills, Is.GreaterThan(0));
        Assert.That(failures.SelectMany(entry => entry.Value.Take(20).Select(line => $"{entry.Key} {line}")), Is.Empty,
            $"{failures.Sum(entry => entry.Value.Count)} stored values are not the played client's");
    }

    // Without a played client every stored skill keeps the data pack's element, attack type and cooldown group.
    [Test]
    public void WithoutPlayedClient_PackBasicIsStored() {
        if (data!.Played != null) {
            Assert.Ignore("MS2_PLAYED_CLIENT_XML is set; EveryClientSkillField_IsTheClients covers this data");
        }
        var failures = new List<string>();
        int rows = 0;
        foreach ((int id, HashSet<(int Element, int AttackType, int CooldownGroup)> values) in data.PackBasics) {
            if (!data.Mapped.TryGetValue(id, out StoredSkillMetadata? stored)) {
                continue;
            }
            rows++;
            var kept = ((int) stored.Property.Element, (int) stored.Property.AttackType, stored.State.CooldownGroupId);
            if (!values.Contains(kept)) {
                failures.Add($"{id}: stored {kept}, the pack's {string.Join("/", values)}");
            }
        }
        Assert.That(rows, Is.GreaterThan(0));
        Assert.That(failures, Is.Empty, $"of {rows} stored skills");
    }
}
