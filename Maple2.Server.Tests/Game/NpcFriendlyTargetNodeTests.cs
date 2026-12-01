using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;

namespace Maple2.Server.Tests.Game;

// A target node's target="friendly" or "hostile" picks the side the npc searches on every node type, not only on
// hasAdditional nodes (KR and NA AI_KritiasSlime_MiniPuzzle_TypeA/B: a friendly npc, `<node name="target" type="near"
// target="friendly" from="10" to="600" />`, its comment: target the friendly player who has the challenger effect, and
// face it while it waits for the player's bow).
[NonParallelizable]
public class NpcFriendlyTargetNodeTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];

    private static AiMetadata.TargetNode Near(NodeAiTarget side) =>
        new("target", [], NodeTargetType.Near, 0, 0, 0, 0, 10, 600, Vector3.Zero, side, false, 0, 0, false);

    // The npc of the given side, with no target, runs the node; the player stands 300 from it.
    private IActor? RunNode(int friendly, NodeAiTarget side) {
        NpcMetadata metadata = AiStateTests.Npc(CasterId);
        CasterMetadata = metadata with { Basic = metadata.Basic with { Friendly = friendly } };
        StartCaster(Rig);
        typeof(BattleState).GetProperty(nameof(BattleState.Target))!.SetValue(npc.BattleState, null);
        test.Session.Player.Position = npc.Position - new Vector3(300, 0, 0);
        typeof(AiState).GetMethod("ProcessNode", Any, [typeof(AiMetadata.TargetNode)])!.Invoke(npc.AiState, [Near(side)]);
        return npc.BattleState.Target;
    }

    [Test]
    public void FriendlyNpc_FriendlyNear_TakesThePlayer() {
        Assert.That(RunNode(1, NodeAiTarget.Friendly), Is.SameAs(test.Session.Player));
    }

    // The node's side turns with the npc's own: a monster's friendly side is the monsters.
    [Test]
    public void Monster_FriendlyNear_LeavesThePlayer() {
        Assert.That(RunNode(0, NodeAiTarget.Friendly), Is.Null);
    }

    [TestCase(0, NodeAiTarget.Hostile)]
    [TestCase(0, NodeAiTarget.DefaultTarget)]
    public void Monster_HostileNear_TakesThePlayer(int friendly, NodeAiTarget side) {
        Assert.That(RunNode(friendly, side), Is.SameAs(test.Session.Player));
    }

    // Every target node with a side in the data pack's AI files (Server.m2d, as AiMapper maps it), and the npcs of the
    // data pack's Xml.m2d that run them: a friendly side is on a friendly npc's near node or on a hasAdditional node,
    // and the friendly npcs' near nodes have a window the npc's sight reaches into. Needs MS2_DATA_FOLDER: Assert.Ignore
    // without the data pack.
    [Test]
    public void EveryFriendlyTargetNode() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Server.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Server.m2d");
        }
        List<AiMetadata> ais;
        using (var reader = new M2dReader(Path.Combine(root!, "Server.m2d"))) {
            var mapper = new AiMapper(reader);
            mapper.Process();
            ais = mapper.Results.ToList();
        }
        var friendly = new List<(string File, AiMetadata.TargetNode Node)>();
        foreach (AiMetadata ai in ais) {
            foreach (AiMetadata.Entry entry in ai.Reserved.Concat(ai.Battle).Concat(ai.BattleEnd).Concat(ai.AiPresets)) {
                Walk(entry, node => {
                    if (node.Target == NodeAiTarget.Friendly) {
                        friendly.Add((ai.Name, node));
                    }
                });
            }
        }
        var files = friendly.Select(row => row.File).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<NpcMetadata> npcs = NpcDataRulesTests.Rows().Where(row => files.Contains(row.AiPath)).ToList();

        TestContext.Out.WriteLine($"{ais.Count} AI files; friendly target nodes: "
                                  + string.Join(", ", friendly.Select(row => $"{row.File} {row.Node.Type}"))
                                  + "; npcs: " + string.Join(", ", npcs.Select(row => $"{row.Id} {row.AiPath} friendly={row.Basic.Friendly}")));
        Assert.Multiple(() => {
            Assert.That(friendly.Where(row => row.Node.Type == NodeTargetType.Near), Is.Not.Empty);
            Assert.That(npcs, Is.Not.Empty);
            foreach ((string file, AiMetadata.TargetNode node) in friendly.Where(row => row.Node.Type != NodeTargetType.HasAdditional)) {
                Assert.That(node.Type, Is.EqualTo(NodeTargetType.Near), file);
                foreach (NpcMetadata row in npcs.Where(row => string.Equals(row.AiPath, file, StringComparison.OrdinalIgnoreCase))) {
                    Assert.That(row.Basic.Friendly, Is.EqualTo(1), $"{row.Id} {file}");
                    Assert.That(node.From, Is.LessThan(row.Distance.Sight), $"{row.Id} {file}");
                }
            }
        });
    }

    private static void Walk(AiMetadata.Entry entry, Action<AiMetadata.TargetNode> found) {
        if (entry is AiMetadata.TargetNode target) {
            found(target);
        }
        if (entry is AiMetadata.ConditionsNode conditions) {
            foreach (AiMetadata.Condition condition in conditions.Conditions) {
                Walk(condition, found);
            }
        }
        if (entry is AiMetadata.Node node) {
            foreach (AiMetadata.Entry child in node.Entries) {
                Walk(child, found);
            }
        }
    }
}
