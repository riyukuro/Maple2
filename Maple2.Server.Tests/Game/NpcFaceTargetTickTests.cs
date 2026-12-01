using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;

namespace Maple2.Server.Tests.Game;

// An AI skill node with faceTarget="3" and a faceTargetTick (AI_Primadonna's rose vines: faceTargetTick="1200"): the
// casting npc keeps turning to its target for that many ms from the cast start, then holds its facing.
[NonParallelizable]
public class NpcFaceTargetTickTests : NpcCastFixture {
    private const int SkillId = 50100031;
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_F"];
    private static readonly Dictionary<string, (string Name, float Time)[]> Keys = new() {
        ["Attack_01_F"] = [("end", 4.5f)],
    };

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    // The AI casts the npc's skill idx 1 through its skill node.
    private void CastNode(int faceTarget, int faceTargetTick) {
        CasterMetadata = AiStateTests.Npc(CasterId, new NpcMetadataSkill([new NpcMetadataSkill.Entry(SkillId, 1)], 0));
        StartCaster(Rig, Keys, Skill(SkillId, ("Attack_01_F", "p0")));
        var node = new AiMetadata.SkillNode("skill", [], 1, 0, 100, false, Vector3.Zero, faceTarget, faceTargetTick, 0, 0, 0, false);
        typeof(AiState).GetMethod("ProcessNode", Any, [typeof(AiMetadata.SkillNode)])!.Invoke(npc.AiState, [node]);
        npc.TaskState.Update(Field.FieldTick);
        Assert.That(npc.MovementState.CastTask, Is.Not.Null, "the node's cast runs");
    }

    // The player steps to the npc's side; the field runs the given ms on.
    private Vector3 PlayerStepsAside(long ms) {
        Vector3 aside = npc.Position + new Vector3(0, 800, 0);
        test.Session.Player.Position = aside;
        SetTick(Field.FieldTick + ms);
        npc.MovementState.Update(Field.FieldTick);
        return Vector3.Normalize(aside - npc.Position);
    }

    [Test]
    public void FaceTarget3_FollowsTheTargetDuringTheTick() {
        CastNode(3, 1200);
        Assert.That(Vector3.Dot(npc.Transform.FrontAxis, Vector3.Normalize(-npc.Position)), Is.GreaterThan(0.99f), "the cast starts facing the target");

        Vector3 aside = PlayerStepsAside(500);
        Assert.That(Vector3.Dot(npc.Transform.FrontAxis, aside), Is.GreaterThan(0.99f), "500 ms in, the npc turned to the target");
    }

    [Test]
    public void FaceTarget3_HoldsTheFacingAfterTheTick() {
        CastNode(3, 1200);
        Vector3 front = npc.Transform.FrontAxis;

        PlayerStepsAside(1300);
        Assert.That(Vector3.Dot(npc.Transform.FrontAxis, front), Is.GreaterThan(0.99f), "after the tick the npc keeps its facing");
    }

    // A target that died during the tick is not turned to (the battle state drops it at the npc's next update).
    [Test]
    public void FaceTarget3_DoesNotTurnToADeadTarget() {
        CastNode(3, 1200);
        Vector3 front = npc.Transform.FrontAxis;
        typeof(Maple2.Server.Game.Model.FieldPlayer).GetField("isDead", Any)!.SetValue(test.Session.Player, true);

        PlayerStepsAside(500);
        Assert.That(Vector3.Dot(npc.Transform.FrontAxis, front), Is.GreaterThan(0.99f));
    }

    // faceTarget 1 (and 3 without a tick) turns once, at the cast start.
    [TestCase(1, 1200)]
    [TestCase(3, 0)]
    public void OtherFaceTargets_TurnOnlyAtTheStart(int faceTarget, int faceTargetTick) {
        CastNode(faceTarget, faceTargetTick);
        Vector3 front = npc.Transform.FrontAxis;

        PlayerStepsAside(500);
        Assert.That(Vector3.Dot(npc.Transform.FrontAxis, front), Is.GreaterThan(0.99f));
    }

    // Every AI file of the data pack's Server.m2d as the ingest maps it (AiMapper): each skill node with a
    // faceTargetTick has faceTarget 3 and no facePos, and the tick is in ms (the older values in seconds, 0.9 to 2.0,
    // are commented out). Needs MS2_DATA_FOLDER (with Server.m2d): Assert.Ignore without the data pack.
    [Test]
    public void EveryFaceTargetTickNodeTracksInMs() {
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

        var ticked = new List<(string File, AiMetadata.SkillNode Node)>();
        foreach (AiMetadata ai in ais) {
            foreach (AiMetadata.Entry entry in ai.Reserved.Concat(ai.Battle).Concat(ai.BattleEnd).Concat(ai.AiPresets)) {
                Walk(ai.Name, entry, ticked);
            }
        }

        TestContext.Out.WriteLine($"{ais.Count} AI files; skill nodes with a faceTargetTick: {ticked.Count} in "
                                  + string.Join(", ", ticked.Select(row => row.File).Distinct()));
        Assert.Multiple(() => {
            Assert.That(ticked, Is.Not.Empty);
            foreach ((string file, AiMetadata.SkillNode node) in ticked) {
                Assert.That(node.FaceTarget, Is.EqualTo(3), $"{file} idx {node.Idx}");
                Assert.That(node.FacePos, Is.EqualTo(Vector3.Zero), $"{file} idx {node.Idx}");
                Assert.That(node.FaceTargetTick, Is.InRange(100, 10_000), $"{file} idx {node.Idx}");
            }
        });
    }

    private static void Walk(string file, AiMetadata.Entry entry, List<(string, AiMetadata.SkillNode)> ticked) {
        if (entry is AiMetadata.SkillNode { FaceTargetTick: > 0 } skill) {
            ticked.Add((file, skill));
        }
        if (entry is AiMetadata.ConditionsNode conditions) {
            foreach (AiMetadata.Condition condition in conditions.Conditions) {
                Walk(file, condition, ticked);
            }
        }
        if (entry is AiMetadata.Node node) {
            foreach (AiMetadata.Entry child in node.Entries) {
                Walk(file, child, ticked);
            }
        }
    }
}
