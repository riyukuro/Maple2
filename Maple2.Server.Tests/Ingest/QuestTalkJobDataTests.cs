using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using M2dXmlGenerator;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// The quest talks for one job (jobCondition of a quest's <script>) over the data as the ingest maps it: each opens for
// its own job, and every other job hears its own talk or the tier's first (NpcTalkUtil.FirstQuestState). Before, every
// job heard the tier's first: all jobs the Knight's talk at the second job advancement (40002793). Needs MS2_DATA_FOLDER
// (the data pack's folder, with Xml.m2d): Assert.Ignore without it, so CI runs none of it.
[NonParallelizable]
public class QuestTalkJobDataTests {
    private static readonly JobCode[] Jobs = Enum.GetValues<JobCode>().Where(job => job != JobCode.None).ToArray();

    private static List<ScriptMetadata>? quests;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d");
        }
        if (quests != null) {
            return;
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);

        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var reader = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) || !System.IO.File.Exists(playedPath) ? null : new M2dReader(playedPath);
            // The filter the ingest sets (Program.cs): the pack's feature table, then the played client's when there is one.
            Filter.Load(reader, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                Dictionary<string, int>? enabled = FeatureLevels.PlayedEnabled(played, locale, env, out int _);
                if (enabled != null) {
                    FeatureLocaleFilter.Features = enabled;
                }
            }
            quests = MappedRows.Get("en", Path.Combine(root!, "Xml.m2d"), played == null ? null : playedPath,
                language => new ScriptMapper(reader, language, played)).Where(script => script.Type == ScriptType.Quest).ToList();
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    [Test]
    public void EveryJobTalk_OpensForItsJobOnly() {
        int rows = 0;
        var owners = new HashSet<int>();
        var wrong = new List<string>();
        foreach (ScriptMetadata quest in quests!) {
            foreach (IGrouping<int, ScriptState> tier in quest.States.Values.Where(state => state.Id is >= 100 and < 400).GroupBy(state => state.Id / 100 * 100)) {
                Dictionary<JobCode, int> own = tier.Where(state => state.JobCondition is { } job && job != JobCode.None)
                    .ToDictionary(state => state.JobCondition!.Value, state => state.Id);
                rows += own.Count;
                if (own.Count > 0) {
                    owners.Add(quest.Id);
                }
                int first = tier.Min(state => state.Id);
                foreach (JobCode job in Jobs) {
                    int expected = own.GetValueOrDefault(job, first);
                    int? opened = NpcTalkUtil.FirstQuestState(quest.States, tier.Key, job)?.Id;
                    if (opened != expected) {
                        wrong.Add($"{quest.Id} tier {tier.Key} {job}: {opened}, expected {expected}");
                    }
                }
            }
        }
        TestContext.Out.WriteLine($"{rows} job talks of {owners.Count} quests, {quests!.Count} quest scripts");
        Assert.Multiple(() => {
            Assert.That(wrong, Is.Empty);
            Assert.That(rows, Is.EqualTo(35));
            Assert.That(owners, Has.Count.EqualTo(21));
        });
    }

    [TestCase(40002793, 300, JobCode.Knight, 300)]
    [TestCase(40002793, 300, JobCode.Berserker, 320)]
    [TestCase(40002793, 300, JobCode.SoulBinder, 392)]
    [TestCase(10001003, 100, JobCode.SoulBinder, 102)]
    [TestCase(10001003, 100, JobCode.Knight, 100)]
    [TestCase(50100670, 300, JobCode.RuneBlader, 302)]
    [TestCase(50100670, 200, JobCode.RuneBlader, 200)]
    public void ANamedQuest(int questId, int tier, JobCode job, int state) {
        ScriptMetadata quest = quests!.Single(script => script.Id == questId);
        Assert.That(NpcTalkUtil.FirstQuestState(quest.States, tier, job)?.Id, Is.EqualTo(state));
    }
}
