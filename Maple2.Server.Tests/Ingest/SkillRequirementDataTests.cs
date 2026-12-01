using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser;
using Maple2.File.Parser.Tools;
using Maple2.File.Parser.Xml.Skill;
using Maple2.Tools;

namespace Maple2.Server.Tests.Ingest;

// The skill book's learn requirements the server stores (SkillMetadataUpgrade, from the data pack's skill levels
// <upgrade level skillIDs skillLevels questIDs> as the parser picks a level under the features the ingest turns on)
// against the played client's job.xml rows (<skills><v requireLevel requireSkillIDs requireSkillLevels
// requireQuestID>), which the client's book checks. A skill level the pack holds under several feature names
// (10500021: CharacterBalance_01 3,1 and a plain 3,3; 10700091: JobChange_01 6,4, CharacterBalance_01 5,3 and a plain
// 6,4) is right only under the client's pick, the highest enabled feature (CFeatureManager::SelectFeatureElement).
// Needs MS2_DATA_FOLDER (the data pack's folder, with Xml.m2d) and MS2_PLAYED_CLIENT_XML (the played client's Xml.m2d),
// LOCALE and MS2_FEATURE_ENV as the ingest takes them: every test here calls Assert.Ignore without them, so CI runs
// none of them.
[NonParallelizable]
public class SkillRequirementDataTests {
    private sealed record Row(int Job, int SkillId, int[] RequireLevels, int[] SkillIds, int[] SkillLevels, int QuestId);

    private sealed record Upgrade(int Level, int[] SkillIds, int[] SkillLevels, int[] QuestIds);

    private static List<Row>? rows;
    // The row count and the two pinned rows are KR Live's; another locale's played client compares its rows only.
    private static bool kr;
    private static Dictionary<int, Dictionary<short, Upgrade?>>? upgrades;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))
            || string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath)) {
            Assert.Ignore("MS2_DATA_FOLDER and MS2_PLAYED_CLIENT_XML are not set to a data pack and a played client's Xml.m2d");
        }
        if (rows != null) {
            return;
        }
        Assert.That(Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        kr = locale == "KR";
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xmlReader = new M2dReader(Path.Combine(root, "Xml.m2d"));
            using var playedReader = new M2dReader(playedPath);
            // As the ingest sets the filter (Program.cs).
            Filter.Load(xmlReader, locale, env);
            FeatureLevels.Apply();
            Dictionary<string, int>? played = FeatureLevels.PlayedEnabled(playedReader, locale, env, out int level);
            Assert.That(played != null && level > 0, Is.True, $"the played client has no {env} level for {locale}");
            FeatureLocaleFilter.Features = played!;

            XmlDocument job = playedReader.GetXmlDocument(playedReader.Files.First(file => file.Name == "table/job.xml"));
            rows = Rows(job);
            HashSet<int> ids = rows.Select(row => row.SkillId).ToHashSet();
            upgrades = new Dictionary<int, Dictionary<short, Upgrade?>>();
            foreach ((int id, string _, SkillData data) in new SkillParser(xmlReader, "en").Parse()) {
                if (ids.Contains(id)) {
                    upgrades[id] = data.level.ToDictionary(skillLevel => skillLevel.value, skillLevel => skillLevel.upgrade == null ? null
                        : new Upgrade(skillLevel.upgrade.level, skillLevel.upgrade.skillIDs, skillLevel.upgrade.skillLevels, skillLevel.upgrade.questIDs));
                }
            }
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    private static List<Row> Rows(XmlDocument job) {
        var result = new List<Row>();
        foreach (XmlElement group in job.SelectNodes("/ms2/job")!.OfType<XmlElement>().Where(ClientListedRows.Available)) {
            int code = int.Parse(group.GetAttribute("jobGroupID"));
            foreach (XmlElement row in group.SelectNodes("skills/v")!.OfType<XmlElement>().Where(ClientListedRows.Available)) {
                result.Add(new Row(code, int.Parse(row.GetAttribute("skillID")), Ints(row, "requireLevel"), Ints(row, "requireSkillIDs"),
                    Ints(row, "requireSkillLevels"), int.TryParse(row.GetAttribute("requireQuestID"), out int quest) ? quest : 0));
            }
        }
        return result;
    }

    private static int[] Ints(XmlElement row, string name) =>
        row.GetAttribute(name).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();

    private static Upgrade? Stored(int skillId, short level) =>
        upgrades!.TryGetValue(skillId, out Dictionary<short, Upgrade?>? levels) && levels.TryGetValue(level, out Upgrade? upgrade) ? upgrade : null;

    [Test]
    public void EveryJobRow_HasTheClientsRequirementsAtEachLevel() {
        if (kr) {
            Assert.That(rows, Has.Count.EqualTo(337));
        }
        var differences = new List<string>();
        int levels = 0;
        foreach (Row row in rows!) {
            if (!upgrades!.TryGetValue(row.SkillId, out Dictionary<short, Upgrade?>? stored)) {
                differences.Add($"{row.SkillId} (job {row.Job}): no skill in the data pack");
                continue;
            }
            // requireLevel lists the character level of skill level 1, 2, ...; a level the pack lacks is not learnable.
            for (int i = 0; i < row.RequireLevels.Length; i++) {
                if (!stored.TryGetValue((short) (i + 1), out Upgrade? upgrade)) {
                    continue;
                }
                levels++;
                if ((upgrade?.Level ?? 0) != row.RequireLevels[i]) {
                    differences.Add($"{row.SkillId} level {i + 1}: character level {upgrade?.Level ?? 0}, client {row.RequireLevels[i]}");
                }
            }
            // The required skills and quest: the pack lists them at the levels that have them, the client once per row.
            foreach ((short value, Upgrade? upgrade) in stored) {
                if (upgrade == null || upgrade.SkillIds.Length == 0 && upgrade.QuestIds.Length == 0) {
                    continue;
                }
                if (upgrade.SkillIds.Length > 0 && (!upgrade.SkillIds.SequenceEqual(row.SkillIds)
                        || !upgrade.SkillLevels.SequenceEqual(row.SkillLevels))) {
                    differences.Add($"{row.SkillId} level {value}: skills {string.Join(',', upgrade.SkillIds)} at {string.Join(',', upgrade.SkillLevels)}, "
                                    + $"client {string.Join(',', row.SkillIds)} at {string.Join(',', row.SkillLevels)}");
                }
                if (upgrade.QuestIds.Length > 0 && row.QuestId != 0 && !upgrade.QuestIds.Contains(row.QuestId)) {
                    differences.Add($"{row.SkillId} level {value}: quests {string.Join(',', upgrade.QuestIds)}, client {row.QuestId}");
                }
            }
            if (row.SkillIds.Length > 0 && !stored.Values.Any(upgrade => upgrade?.SkillIds.Length > 0)) {
                differences.Add($"{row.SkillId}: no required skills, client {string.Join(',', row.SkillIds)}");
            }
            if (row.QuestId != 0 && !stored.Values.Any(upgrade => upgrade?.QuestIds.Contains(row.QuestId) == true)) {
                differences.Add($"{row.SkillId}: no required quest, client {row.QuestId}");
            }
        }
        TestContext.Out.WriteLine($"{rows.Count} rows, {levels} skill levels compared, {differences.Count} differences");
        Assert.That(differences, Is.Empty);
    }

    // The two rows the feature names decide (see the class comment).
    [Test]
    public void TheFeaturePick_GivesTheClientsSkillLevels() {
        if (!kr) {
            Assert.Ignore("the two rows are KR Live's");
        }
        Upgrade? archer = Stored(10500021, 1);
        Upgrade? thief = Stored(10700091, 1);
        Assert.Multiple(() => {
            Assert.That(archer?.SkillIds, Is.EqualTo(new[] { 10500001, 10500011 }));
            Assert.That(archer?.SkillLevels, Is.EqualTo(new[] { 3, 1 }));
            Assert.That(thief?.SkillLevels, Is.EqualTo(new[] { 6, 4 }));
        });
    }
}
