using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using M2dXmlGenerator;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.Ingest.Utils;
using Maple2.File.IO;
using Maple2.File.Parser.Tools;
using Maple2.Model.Metadata;
using Maple2.Server.Tests.Game;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Ingest;

// The npc AI the fork builds itself (MS2_REBUILT_TABLES npcAi, npcAiNamed): which tree an npc gets, and its shape.
[NonParallelizable]
public class RebuiltNpcAiTests {
    private const string OwnFile = "AI_Own.xml";

    private static readonly Dictionary<(int, short), NpcSkillShape> Skills = new() {
        [(1, 1)] = new NpcSkillShape("Attack_01_A", true),
        [(2, 1)] = new NpcSkillShape("Attack_02_A", true),
        [(2, 3)] = new NpcSkillShape("Attack_02_A", true),
        [(3, 1)] = new NpcSkillShape("Attack_03_A", true),
        [(4, 1)] = new NpcSkillShape("Buff_A", false),
        [(5, 1)] = new NpcSkillShape("Attack_Idle_A", true),
    };

    private static NpcMetadata Npc(int id, string ai, params (int Id, short Level, int Prob)[] skills) =>
        AiStateTests.Npc(id, new NpcMetadataSkill(skills.Select(skill => new NpcMetadataSkill.Entry(skill.Id, skill.Level, skill.Prob)).ToArray(), 1500)) with { AiPath = ai };

    private static Dictionary<int, NpcBattlePatterns.Pattern> Patterns(string npcs) =>
        NpcBattlePatterns.Read(XDocument.Parse($"<npcBattlePatterns>{npcs}</npcBattlePatterns>"));

    private static (NpcMetadata[] Npcs, IReadOnlyDictionary<string, AiMetadata> Trees, RebuiltNpcAi Ai) Build(string patterns, params NpcMetadata[] npcs) {
        var ai = new RebuiltNpcAi(true, true, Patterns(patterns), Skills);
        NpcMetadata[] rebuilt = ai.Apply(npcs).ToArray();
        return (rebuilt, ai.Trees, ai);
    }

    // Every node of a tree, its conditions among them.
    private static IEnumerable<Entry> Nodes(IEnumerable<Entry> entries) => entries.SelectMany(entry =>
        Nodes(entry is ConditionsNode node ? node.Conditions.Concat(node.Entries) : (entry as Node)?.Entries ?? []).Prepend(entry));

    private static int[] Casts(IEnumerable<Entry> entries) => Nodes(entries).OfType<SkillNode>().Select(node => node.Idx).ToArray();

    [Test]
    public void AnNpcRunsIntoReachCastsAndStands() {
        (NpcMetadata[] npcs, var trees, _) = Build("", Npc(1, "AI_DefaultNew.xml", (1, 1, 0)));
        Assert.That(npcs[0].AiPath, Is.EqualTo("Rebuilt/Skill1x100.xml"));
        Assert.That(npcs[0].Skill.Cooldown, Is.EqualTo(0), "the stand is in the tree");
        var trace = (TraceNode) trees[npcs[0].AiPath].Battle.Single();
        Assert.That((trace.Limit, trace.SkillIdx), Is.EqualTo((RebuiltNpcAi.RunLimit, 1)));
        var reach = (ConditionsNode) trace.Entries.Single();
        Assert.That(reach.Conditions[0], Is.TypeOf<SkillRangeCondition>());
        var cast = (SkillNode) reach.Conditions[0].Entries.Single();
        Assert.That(((StandbyNode) cast.Entries.Single()).Limit, Is.EqualTo(1100));
        Assert.That(reach.Conditions[1], Is.TypeOf<TrueCondition>());
        Assert.That(Casts(reach.Conditions[1].Entries), Is.Empty, "a target it did not reach is not cast at");
    }

    // The recorded stands: 1.1 s from a cast's end to the next cast, 0.5 s after the list's second skill. A coolDown of the
    // server pack changes nothing.
    [TestCase(0)]
    [TestCase(1500)]
    [TestCase(5000)]
    public void TheStandGoesByTheSkillsPlace(int coolDown) {
        NpcMetadata npc = Npc(1, "AI_DefaultNew.xml", (1, 1, 0), (2, 1, 0), (3, 1, 0), (2, 3, 0));
        (NpcMetadata[] npcs, var trees, _) = Build("", npc with { Skill = npc.Skill with { Cooldown = coolDown } });
        Assert.That(npcs[0].Skill.Cooldown, Is.EqualTo(0));
        Assert.That(Nodes(trees[npcs[0].AiPath].Battle).OfType<SkillNode>().Select(cast => (cast.Idx, ((StandbyNode) cast.Entries.Single()).Limit)),
            Is.EqualTo(new[] { (1, 1100), (2, 500), (3, 1100), (4, 1100) }));
    }

    [Test]
    public void TheClientsProbsAreTheShares() {
        (NpcMetadata[] npcs, var trees, _) = Build("", Npc(1, "AI_DefaultNew.xml", (1, 1, 80), (2, 1, 0), (3, 1, 20)));
        var select = (SelectNode) trees[npcs[0].AiPath].Battle.Single();
        Assert.That(select.Prob, Is.EqualTo(new[] { 80, 20 }));
        Assert.That(select.useNpcProb, Is.False);
        Assert.That(Casts(select.Entries), Is.EqualTo(new[] { 1, 3 }));
    }

    [Test]
    public void WithoutProbsTwoSkillsAre70To30AndMoreAreEven() {
        (NpcMetadata[] npcs, var trees, _) = Build("", Npc(1, "AI_DefaultNew.xml", (1, 1, 0), (2, 1, 0)), Npc(2, "AI_DefaultNew.xml", (1, 1, 0), (2, 1, 0), (3, 1, 0)));
        Assert.That(((SelectNode) trees[npcs[0].AiPath].Battle.Single()).Prob, Is.EqualTo(new[] { 70, 30 }));
        Assert.That(((SelectNode) trees[npcs[1].AiPath].Battle.Single()).Prob.Distinct().Count(), Is.EqualTo(1));
    }

    // Skill 5's motion is an idle one, 9 has no data.
    [Test]
    public void AnIdleMotionAndAnUnknownSkillAreLeftOut() {
        (NpcMetadata[] npcs, var trees, _) = Build("", Npc(1, "AI_DefaultNew.xml", (5, 1, 0), (9, 1, 0), (2, 1, 0)), Npc(2, "AI_DefaultNew.xml", (5, 1, 0)));
        Assert.That(Casts(trees[npcs[0].AiPath].Battle), Is.EqualTo(new[] { 3 }));
        Assert.That(Casts(trees[npcs[1].AiPath].Battle), Is.EqualTo(new[] { 1 }), "its only skill is cast");
    }

    [Test]
    public void ASkillWithoutAReachIsCastWhereItStands() {
        (NpcMetadata[] npcs, var trees, _) = Build("", Npc(1, "AI_DefaultNew.xml", (4, 1, 0)));
        Assert.That(trees[npcs[0].AiPath].Battle.Single(), Is.TypeOf<SkillNode>());
    }

    // The name is the key of the ai table: 60 skills written out would not fit it.
    [Test]
    public void ALongSkillListIsNamedAfterItsNpc() {
        (int, short, int)[] many = Enumerable.Range(0, 60).Select(i => (i % 3 + 1, (short) 1, 0)).ToArray();
        (NpcMetadata[] npcs, var trees, _) = Build("", Npc(7, "AI_DefaultNew.xml", many), Npc(8, "AI_DefaultNew.xml", many[..59]));
        Assert.That(npcs.Select(npc => npc.AiPath), Is.EqualTo(new[] { "Rebuilt/Npc7.xml", "Rebuilt/Npc8.xml" }));
        Assert.That(Casts(trees[npcs[0].AiPath].Battle), Has.Length.EqualTo(60));
        Assert.That(Casts(trees[npcs[1].AiPath].Battle), Has.Length.EqualTo(59));
    }

    [Test]
    public void AnNpcThatCannotRunHasNoTrace() {
        NpcMetadata still = Npc(1, "AI_DefaultNew.xml", (1, 1, 0));
        (NpcMetadata[] npcs, var trees, _) = Build("", still with { Action = still.Action with { RunSpeed = 0 } }, still with { Id = 2 });
        Assert.That(Nodes(trees[npcs[0].AiPath].Battle).OfType<TraceNode>(), Is.Empty);
        Assert.That(Nodes(trees[npcs[1].AiPath].Battle).OfType<TraceNode>(), Is.Not.Empty);
    }

    [Test]
    public void AnNpcWithNothingToCastOnlyStands() {
        (NpcMetadata[] npcs, var trees, RebuiltNpcAi ai) = Build("", Npc(1, OwnFile));
        Assert.That(trees[npcs[0].AiPath].Battle.Single(), Is.TypeOf<StandbyNode>());
        Assert.That(ai.Count.NoSkill, Is.EqualTo(1));
    }

    [Test]
    public void AnNpcWithoutAnAiStaysWithoutOne() {
        (NpcMetadata[] npcs, _, _) = Build("", Npc(1, "", (1, 1, 0)));
        Assert.That(npcs[0].AiPath, Is.EqualTo(""));
        Assert.That(npcs[0].Skill.Cooldown, Is.EqualTo(1500));
    }

    private const string Fight = """
        <npc id="1" source="KMS2" fights="1" casts="40">
          <move skills="1:1" weight="60" casts="24"/>
          <move skills="2:1 3:1" weight="40" hp="50-0" link="250" rest="1500" casts="16"/>
        </npc>
        """;

    [Test]
    public void ARecordedFightGivesPhasesAndChains() {
        (NpcMetadata[] npcs, var trees, RebuiltNpcAi ai) = Build(Fight, Npc(1, OwnFile, (1, 1, 0), (2, 1, 0), (3, 1, 0)));
        Assert.That(npcs[0].AiPath, Is.EqualTo("Rebuilt/Npc1.xml"));
        Assert.That(ai.Count.Recorded, Is.EqualTo(1));
        var phases = (ConditionsNode) trees[npcs[0].AiPath].Battle.Single();
        Assert.That(((HpLessCondition) phases.Conditions[0]).Value, Is.EqualTo(50));
        Assert.That(phases.Conditions[^1], Is.TypeOf<TrueCondition>());
        Assert.That(Casts(phases.Conditions[0].Entries), Is.EqualTo(new[] { 1, 2, 3 }));
        Assert.That(Casts(phases.Conditions[1].Entries), Is.EqualTo(new[] { 1 }));
        SkillNode head = Nodes(phases.Conditions[0].Entries).OfType<SkillNode>().Single(node => node.Idx == 2);
        Assert.That(head.Entries.Select(entry => entry switch {
            StandbyNode stand => $"stand {stand.Limit}",
            SkillNode cast => $"cast {cast.Idx}",
            _ => entry.Name,
        }), Is.EqualTo(new[] { "stand 250", "cast 3", "stand 1500" }));
    }

    // The same file and skill ids is the same monster, at its own skill levels; another file or list is not.
    [Test]
    public void ATwinFightsAsTheRecordedOne() {
        (NpcMetadata[] npcs, var trees, RebuiltNpcAi ai) = Build(Fight, Npc(1, OwnFile, (1, 1, 0), (2, 1, 0), (3, 1, 0)),
            Npc(2, OwnFile, (1, 1, 0), (2, 3, 0), (3, 1, 0)), Npc(3, "AI_Other.xml", (1, 1, 0), (2, 1, 0), (3, 1, 0)));
        Assert.That(ai.Count.Twins, Is.EqualTo(1));
        Assert.That(npcs[1].AiPath, Is.EqualTo("Rebuilt/Npc2.xml"));
        Assert.That(Casts(trees[npcs[1].AiPath].Battle), Is.EqualTo(Casts(trees[npcs[0].AiPath].Battle)));
        Assert.That(npcs[2].AiPath, Is.EqualTo("Rebuilt/Skill1x10_2x10_3x10.xml"));
    }

    [Test]
    public void EachNameSwitchesItsOwnNpcs() {
        NpcMetadata[] both = [Npc(1, "AI_DefaultNew.xml", (1, 1, 0)), Npc(2, OwnFile, (1, 1, 0))];
        var unnamed = new RebuiltNpcAi(true, false, Patterns(""), Skills);
        Assert.That(unnamed.Apply(both).Select(npc => npc.AiPath), Is.EqualTo(new[] { "Rebuilt/Skill1x100.xml", OwnFile }));
        var named = new RebuiltNpcAi(false, true, Patterns(""), Skills);
        Assert.That(named.Apply(both).Select(npc => npc.AiPath), Is.EqualTo(new[] { "AI_DefaultNew.xml", "Rebuilt/Skill1x100.xml" }));
        Assert.That(unnamed.Complete || named.Complete, Is.False, "the rest still comes from the pack");
    }

    [Test]
    public void TheRecordedFightsAreRead() {
        Dictionary<int, NpcBattlePatterns.Pattern> patterns = NpcBattlePatterns.Read();
        Assert.That(patterns, Has.Count.GreaterThan(150));
        foreach (NpcBattlePatterns.Pattern pattern in patterns.Values) {
            Assert.That(pattern.Moves, Is.Not.Empty, $"{pattern.NpcId}");
            Assert.That(pattern.Moves.Select(move => move.MaxHp - move.MinHp), Is.All.GreaterThanOrEqualTo(5), $"{pattern.NpcId}");
        }
    }

    [TestCase("<npc id=\"1\" casts=\"9\"><move skills=\"1:1\" weight=\"0\"/></npc>")]
    [TestCase("<npc id=\"1\" casts=\"9\"><move skills=\"\" weight=\"5\"/></npc>")]
    [TestCase("<npc id=\"1\" casts=\"9\"><move skills=\"1:1\" weight=\"5\" hp=\"40-40\"/></npc>")]
    public void ABadRowStopsTheIngest(string npc) {
        Assert.Throws<InvalidDataException>(() => Patterns(npc));
    }

    [Test]
    public void TheTreesNeedTheNpcsFirst() {
        Assert.Throws<InvalidOperationException>(() => _ = new RebuiltNpcAi(true, true, Patterns(""), Skills).Trees);
    }

    // Every npc of the data folder: its tree is there, its nodes have names of their own (the Game server keeps a node's
    // cooltime by its name) and cast only skills the npc has, and nothing of the pack's AI is left.
    [Test]
    public void EveryNpcOfTheDataGetsATree() {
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
            RebuiltNpcAi ai = RebuiltNpcAi.Create(RebuiltTables.Parse("all"), xml, "en", played)!;
            var npcs = new NpcMapper(xml, "en", played, null, server, ai);
            npcs.Process();
            var trees = new AiMapper(server, ai);
            trees.Process();
            Dictionary<string, AiMetadata> byName = trees.Results.ToDictionary(tree => tree.Name);

            Assert.That(byName.Keys.Where(name => !name.StartsWith(RebuiltNpcAi.Folder)),
                Is.EquivalentTo(new[] { "AI_Default.xml", "Pet/AI_DefaultPetBattle.xml", "Pet/AI_DefaultPetTaming.xml" }));
            foreach (AiMetadata tree in byName.Values) {
                Assert.That(Nodes(tree.Battle).Select(node => node.Name), Is.Unique, tree.Name);
                Assert.That(tree.Name, Has.Length.LessThanOrEqualTo(RebuiltNpcAi.MaxName));
            }
            foreach (NpcMetadata npc in npcs.Results.Where(npc => npc.AiPath != "")) {
                Assert.That(byName, Does.ContainKey(npc.AiPath), $"{npc.Id}");
                Assert.That(Casts(byName[npc.AiPath].Battle), Is.All.InRange(1, Math.Max(1, npc.Skill.Entries.Length)), $"{npc.Id}");
            }
            TestContext.Out.WriteLine($"{npcs.Results.Count} npcs, {byName.Count} trees: {ai.Count}");
            Assert.That(ai.Count.Recorded, Is.GreaterThan(100));
        } finally {
            FeatureLocaleFilter.Features = features;
        }
    }
}
