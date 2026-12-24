using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using M2dXmlGenerator;
using Maple2.Database.Extensions;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// An AI file that asks for the reach of a skill the npc does not have, around the casts of the skills it has.
[NonParallelizable]
public class AiMissingSkillsTests : NpcCastFixture {
    private const string File = "AI_Named.xml";

    private static StandbyNode Standby(int limit) => new("standby", [], limit, 100, "", Vector3.Zero, 1, 0, 0, false);
    private static SkillNode Cast(int idx) => new("skill", [Standby(500)], idx, 0, 100, false, Vector3.Zero, 1, 0, 0, 0, 0, false);
    private static TraceNode Trace(int idx) => new("trace", [], 500, idx, "", 0, 0, 0, 0, false);
    private static ConditionsNode InReach(int idx, Entry then, Entry otherwise) => new("conditions", [], [
        new SkillRangeCondition("skillRange", [then], idx, 0, false),
        new TrueCondition("true", [otherwise]),
    ], 0, 0, false);

    // The file of the Shadow Altar's mobs: in the reach of the third skill it goes on to the first, else it stands.
    private static Entry Altar() => InReach(3, InReach(1, Cast(1), Trace(1)), Standby(600));
    // The file of 21000996: a cast with no other range, else a trace to the missing skill.
    private static Entry Plain() => InReach(3, Cast(1), Trace(3));
    // A range of its own under the missing one, and the only trace is one to the missing skill.
    private static Entry Behind() => InReach(3, InReach(1, Cast(1), Standby(100)), Trace(3));

    private static AiMetadata Tree(params Entry[] battle) => new(File, [], battle, [], []);

    [TestCase(nameof(Altar))]
    [TestCase(nameof(Plain))]
    [TestCase(nameof(Behind))]
    public void AnNpcWithOneSkillRunsUpAndCastsIt(string shape) {
        List<(long Tick, int Skill, float Distance)> casts = Fight(20_000, shape switch {
            nameof(Altar) => Altar(),
            nameof(Plain) => Plain(),
            _ => Behind(),
        });
        Assert.That(casts, Has.Count.GreaterThan(3));
        Assert.That(casts[0].Distance, Is.LessThan(500), "it ran up before the first cast");
    }

    // A tree with a way to a cast is left as it is: the branch of the missing skill stays shut.
    [Test]
    public void ATreeWithAnotherWayIsNotOpened() {
        List<(long Tick, int Skill, float Distance)> casts = Fight(20_000, InReach(2, Cast(2), InReach(1, Cast(1), Trace(1))));
        Assert.That(casts, Has.Count.GreaterThan(3));

        AiMetadata tree = Tree(InReach(3, Cast(1), InReach(1, Cast(1), Trace(1))));
        Assert.That(AiMissingSkills.CloseEveryCast(tree, idx => idx == 1), Is.False);
    }

    [Test]
    public void OnlyCastsOfItsOwnSkillsCount() {
        bool Closed(int skills, params Entry[] battle) => AiMissingSkills.CloseEveryCast(Tree(battle), idx => idx >= 1 && idx <= skills);

        Assert.Multiple(() => {
            Assert.That(Closed(1, Altar()), Is.True);
            Assert.That(Closed(2, Altar()), Is.True);
            Assert.That(Closed(3, Altar()), Is.False, "it has the third skill");
            Assert.That(Closed(1, InReach(3, Cast(3), Standby(600))), Is.False, "nothing it could cast");
            Assert.That(Closed(0, Altar()), Is.False, "no skill at all");
            Assert.That(Closed(1, Altar(), InReach(1, Cast(1), Standby(600))), Is.False, "another way");
        });
        // A cast in a preset is a way too.
        var preset = new AiMetadata(File, [], [Altar(), new AiPreset("p")], [], [new AiPresetDefinition("p", [Cast(1)])]);
        Assert.That(AiMissingSkills.CloseEveryCast(preset, idx => idx == 1), Is.False);
    }

    // The branch of the missing skill may go on in a preset (21500520 of the GMS2 data).
    [Test]
    public void ACastInAPresetBehindTheRangeIsFound() {
        var gate = new SkillRangeCondition("skillRange", [new AiPreset("p")], 3, 0, false);
        var tree = new AiMetadata(File, [], [new ConditionsNode("conditions", [], [gate], 0, 0, false)], [],
            [new AiPresetDefinition("p", [InReach(1, Cast(1), Trace(1))])]);

        Assert.That(AiMissingSkills.CloseEveryCast(tree, idx => idx == 1), Is.True);
        Assert.That(AiMissingSkills.FirstCastBehind(tree, gate, idx => idx == 1), Is.EqualTo(new AiMissingSkills.Cast(1, true)));
    }

    // Every npc of the data folder: where the tree closes every cast off, one of the shut branches holds a cast it has.
    // The KMS2 data has no such npc, the GMS2 data over a hundred.
    [Test]
    public void EveryNpcOfTheDataHasAWayToACast() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Xml.m2d")) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Xml.m2d and Server.m2d");
        }
        string? playedPath = Environment.GetEnvironmentVariable("MS2_PLAYED_CLIENT_XML");
        Assert.That(Maple2.Tools.Locale.TryRead(out string locale, out string localeError), Is.True, localeError);
        Assert.That(FeatureLevels.TryReadEnv(Environment.GetEnvironmentVariable(FeatureLevels.EnvOption), out string env), Is.True);
        Dictionary<string, int> features = FeatureLocaleFilter.Features;
        try {
            using var xml = new M2dReader(Path.Combine(root!, "Xml.m2d"));
            using var server = new M2dReader(Path.Combine(root!, "Server.m2d"));
            using M2dReader? played = string.IsNullOrEmpty(playedPath) ? null : new M2dReader(playedPath);
            Filter.Load(xml, locale, env);
            FeatureLevels.Apply();
            if (played != null) {
                FeatureLocaleFilter.Features = FeatureLevels.PlayedEnabled(played, locale, env, out _)!;
            }
            var npcs = new NpcMapper(xml, "en", played, null, server);
            npcs.Process();
            var trees = new AiMapper(server);
            trees.Process();
            Dictionary<string, AiMetadata> byName = trees.Results.ToDictionary(tree => tree.Name, StringComparer.OrdinalIgnoreCase);

            int checkedNpcs = 0;
            var closed = new List<int>();
            foreach (NpcMetadata npc in npcs.Results) {
                if (!byName.TryGetValue(npc.AiPath, out AiMetadata? tree)) {
                    continue;
                }
                checkedNpcs++;
                int count = npc.Skill.Entries.Length;
                bool Has(int idx) => idx >= 1 && idx <= count;
                if (!AiMissingSkills.CloseEveryCast(tree, Has)) {
                    continue;
                }
                closed.Add(npc.Id);
                Assert.That(Gates(tree.Battle.Concat(tree.AiPresets)).Any(gate => !Has(gate.SkillIdx) && AiMissingSkills.FirstCastBehind(tree, gate, Has) != null),
                    Is.True, $"{npc.Id} {npc.AiPath}");
            }
            TestContext.Out.WriteLine($"{checkedNpcs} npcs with an AI file, {closed.Count} opened: {string.Join(' ', closed)}");
            Assert.That(checkedNpcs, Is.GreaterThan(1000));
            if (locale == "KR") {
                Assert.That(closed, Is.Empty);
            }
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }

    private static IEnumerable<SkillRangeCondition> Gates(IEnumerable<Entry> entries) {
        foreach (Entry entry in entries) {
            if (entry is SkillRangeCondition gate) yield return gate;
            if (entry is ConditionsNode conditions) {
                foreach (SkillRangeCondition below in Gates(conditions.Conditions)) yield return below;
            }
            if (entry is Node node) {
                foreach (SkillRangeCondition below in Gates(node.Entries)) yield return below;
            }
        }
    }

    // The casts of an npc with one skill in a fight from 1000 units away.
    private List<(long Tick, int Skill, float Distance)> Fight(int milliseconds, Entry battle) {
        CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill([new NpcMetadataSkill.Entry(1, 1, 100)], 0)) with {
            AiPath = File,
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 400, [], 0, ""),
        };
        CasterTrees = [Tree(battle)];
        Dictionary<string, (string, float)[]> sequences = new[] { "Idle_A", "Attack_Idle_A", "Walk_A", "Run_A", "Attack_01_A" }.ToDictionary(name => name, _ => new[] { ("end", 1f) });
        StartCaster(sequences.Keys.ToArray(), sequences, Skill(1, ("Attack_01_A", "Hit")));
        List<(long Tick, int Skill, float Distance)> casts = CastsOf(milliseconds);
        Assert.That(test.Errors, Is.Empty);
        return casts;
    }
}
