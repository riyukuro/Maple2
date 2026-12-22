using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// A runaway AI node with a facePos (AI_MushMom: after three hops to one side of the room, `runaway till="800"
// limit="1000"` with the facePos of the other side) runs toward that position instead of straight away from the target.
[NonParallelizable]
public class NpcRunawayFacePosTests : NpcCastFixture {
    private static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];

    [SetUp]
    public void ResetSpawn() => SpawnAt = new Vector3(1000, 0, 0);

    private NpcTask? Runaway(Vector3 facePos) {
        StartCaster(Walker);
        var node = new AiMetadata.RunawayNode("runaway", [], "", 0, 1500, 1000, facePos, 0, 0);
        typeof(AiState).GetMethod("ProcessNode", Any, [typeof(AiMetadata.RunawayNode)])!.Invoke(npc.AiState, [node]);
        NpcTask? task = (NpcTask?) typeof(AiState).GetField("currentTask", Any)!.GetValue(npc.AiState);
        npc.TaskState.Update(Field.FieldTick);
        return task;
    }

    // The field runs the given ms on; returns the npc's way since.
    private Vector3 Walk(long ms) {
        Vector3 start = npc.Position;
        for (long step = 0; step < ms; step += 50) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + 50);
            npc.MovementState.Update(Field.FieldTick);
        }
        return npc.Position - start;
    }

    // The target stands at the origin and the npc at (1000, 0, 0), inside the till of 1500: away is +x, the face
    // position is +y of the npc.
    [Test]
    public void FacePos_RunsTowardIt() {
        NpcTask? task = Runaway(new Vector3(1000, 300, 0));
        Vector3 way = Walk(300);

        Assert.Multiple(() => {
            Assert.That(task, Is.InstanceOf<MovementState.NpcMoveToTask>());
            Assert.That(way.Length(), Is.GreaterThan(1f), "the npc runs");
            Assert.That(Vector3.Normalize(way).Y, Is.GreaterThan(0.9f), "the npc runs toward the face position");
        });
    }

    // Without a facePos the runaway keeps its till from the target. The spot 1500 past the npc is 500 beyond the edge
    // of the floor (2000): the npc backs off as far as the floor goes, instead of standing still.
    [Test]
    public void NoFacePos_BacksOffToTheEdgeOfTheFloor() {
        NpcTask? task = Runaway(Vector3.Zero);
        Vector3 way = Walk(300);

        Assert.Multiple(() => {
            Assert.That(task, Is.InstanceOf<MovementState.NpcMoveTargetDistanceTask>());
            Assert.That(way.Length(), Is.GreaterThan(1f), "the npc runs");
            Assert.That(Vector3.Normalize(way).X, Is.GreaterThan(0.9f), "the npc runs away from the target");
        });

        Walk(20_000);

        Assert.That(npc.Position.X, Is.InRange(1100f, 2000f), "the npc stays on the floor");
    }

    // At the edge already there is no way back: no path, and the npc stands there.
    [Test]
    public void NoFacePos_AtTheEdge_StandsThere() {
        SpawnAt = new Vector3(1980, 0, 0);
        StartCaster(Walker);

        Assert.That(npc.Navigation!.PathAwayFrom(Vector3.Zero, 2500), Is.False);
    }

    // Every AI file of the data pack's Server.m2d as the ingest maps it (AiMapper): each runaway node with a facePos
    // names a point other than the origin and keeps a till; the KR and NA packs have the four of AI_MushMom. Needs
    // MS2_DATA_FOLDER (with Server.m2d): Assert.Ignore without the data pack.
    [Test]
    public void EveryRunawayFacePos() {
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

        var faced = new List<(string File, AiMetadata.RunawayNode Node)>();
        int runaways = 0;
        foreach (AiMetadata ai in ais) {
            foreach (AiMetadata.Entry entry in ai.Reserved.Concat(ai.Battle).Concat(ai.BattleEnd).Concat(ai.AiPresets)) {
                Walk(entry, node => {
                    runaways++;
                    if (node.FacePos != Vector3.Zero) {
                        faced.Add((ai.Name, node));
                    }
                });
            }
        }

        TestContext.Out.WriteLine($"{ais.Count} AI files; runaway nodes: {runaways}, with a facePos: {faced.Count} in "
                                  + string.Join(", ", faced.Select(row => $"{row.File} {row.Node.FacePos}").Distinct()));
        Assert.Multiple(() => {
            Assert.That(faced, Is.Not.Empty);
            foreach ((string file, AiMetadata.RunawayNode node) in faced) {
                Assert.That(node.Till, Is.GreaterThan(0), file);
                Assert.That(float.IsFinite(node.FacePos.X) && float.IsFinite(node.FacePos.Y) && float.IsFinite(node.FacePos.Z), Is.True, file);
            }
        });
    }

    private static void Walk(AiMetadata.Entry entry, Action<AiMetadata.RunawayNode> found) {
        if (entry is AiMetadata.RunawayNode runaway) {
            found(runaway);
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
