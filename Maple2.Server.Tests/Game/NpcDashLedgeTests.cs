using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;

namespace Maple2.Server.Tests.Game;

// An npc's dash off a cliff edge: the floor below is within the dash's step-down limit (750), but the npc lands there
// only when it can walk back up. A dash that dropped it into a valley with no way back left it out of reach of every
// target on the cliff for good (a wave of a defence event whose mobs had to die never ended).
public class NpcDashLedgeTests : NpcCastFixture {
    // No walk or run: the npc takes no 1-block step jumps (AgentNavigation.CanStepJump).
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_A"];
    // With them it does.
    private static readonly string[] WalkerRig = ["Idle_A", "Walk_A", "Run_A", "Attack_Idle_A", "Attack_01_A"];
    private static readonly Dictionary<string, (string Name, float Time)[]> DashKeys = new() {
        ["Attack_01_A"] = [("move0", 0.5f), ("move1", 1.5f), ("end", 2.5f)],
    };

    private bool ramp;
    private bool step;

    // One fixture object runs every test: each starts on the plain cliff.
    [SetUp]
    public void ResetMesh() {
        ramp = false;
        step = false;
    }

    // Navmesh units: a cliff top at height 0 over x 8..20, its edge at x 8 (map x 800, the npc stands at map x 1000);
    // the valley 7.5 (750) below over x -20..7.4 and on to z 40. With ramp, a slope from the top's far side (z 20)
    // down to the valley's far end (z 30) is the way back up; without it the polys of the top and the valley share no edge.
    // With step the valley is one block (1.5) below: the field's navigation links it to the top by 1-block step jumps
    // (NavMeshStepLinks), which the walk filter does not take.
    protected override Navigation BuildNavigation() {
        // Cells of 0.1 from bmin (-20, -7.5, -20): x -20 0, 7.4 274, 8 280, 20 400; y -7.5 0, -1.5 60, 0 75;
        // z -20 0, 20 400, 30 500, 40 600.
        int valley = step ? 60 : 0;
        var verts = new List<int> {
            280, 75, 0, 280, 75, 400, 400, 75, 400, 400, 75, 0, // 0-3 the top
            0, valley, 0, 0, valley, 500, 274, valley, 500, 274, valley, 0, // 4-7 the valley under the edge
            0, valley, 600, 274, valley, 600, 400, valley, 600, 400, valley, 500, // 8-11 the valley's far end
        };
        // Each poly: its 6 vertex slots, then the poly across each edge (vertex i to i + 1); 0xffff for none.
        const int none = 0xffff;
        var polys = new List<int> {
            0, 1, 2, 3, none, none, none, ramp ? 4 : none, none, none, none, none, // 0 the top: the slope at z 20
            4, 5, 6, 7, none, none, none, 2, none, none, none, none, // 1 the valley under the edge
            5, 8, 9, 6, none, none, none, none, 3, 1, none, none, // 2 its far end, x -20..7.4
            6, 9, 10, 11, none, none, 2, none, none, ramp ? 4 : none, none, none, // 3 its far end, x 7.4..20
        };
        if (ramp) {
            polys.AddRange([1, 6, 11, 2, none, none, none, 3, none, 0, none, none]); // 4 the slope
        }
        var option = new DtNavMeshCreateParams {
            verts = verts.ToArray(),
            vertCount = verts.Count / 3,
            polys = polys.ToArray(),
            polyAreas = new int[polys.Count / 12],
            polyFlags = Enumerable.Repeat(1, polys.Count / 12).ToArray(),
            polyCount = polys.Count / 12,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.5f,
            walkableClimb = 0.5f,
            bmin = new RcVec3f(-20, -7.5f, -20),
            bmax = new RcVec3f(20, 1, 40),
            cs = 0.1f,
            ch = 0.1f,
            buildBvTree = true,
            offMeshConVerts = [],
            offMeshConRad = [],
            offMeshConDir = [],
            offMeshConAreas = [],
            offMeshConFlags = [],
            offMeshConUserID = [],
        };
        if (!step) {
            return TriggerHallGameTests.MeshNavigation(option);
        }
        var mesh = new DtNavMesh();
        Assert.That(mesh.Init(DtNavMeshBuilder.CreateNavMeshData(option)!, 6, 0).Succeeded(), Is.True);
        return new Navigation(mesh);
    }

    // A 450 dash from map x 1000 toward the edge at 800 (and its target at the origin): the end position.
    // The npc's AI walks it (a trace node) unless walks is false: then it is one of skills only, as Devorak's
    // (23000007), which moves only by its dash. With hasAi false the npc has no AI at all (an empty AiPath, or a spawn
    // with its AI disabled).
    private Vector3 Dash(bool withRamp, bool walks = true, bool hasAi = true) {
        ramp = withRamp;
        return Dash(Rig, walks, hasAi);
    }

    private Vector3 Dash(string[] rig, bool walks = true, bool hasAi = true) {
        StartCaster(rig, DashKeys, Skill(50100020, 450f, ("Attack_01_A", "p0")));
        AiMetadata.Entry[] battle = walks
            ? [new AiMetadata.TraceNode("trace", [], 4000, 0, "", 0, 80, 0, 0, false)]
            : [new AiMetadata.SkillNode("skill", [], 50100020, 1, 0, false, Vector3.Zero, 1, 0, 0, 0, 0, false)];
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata("AI_DashTest.xml", [], battle, [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, hasAi ? "AI_DashTest.xml" : ""));
        Assert.That(npc.AiState.HasAi, Is.EqualTo(hasAi));
        Assert.That(npc.AiState.Walks, Is.EqualTo(walks && hasAi));
        Assert.That(npc.Position.Z, Is.EqualTo(0).Within(2), "spawned on the top");
        npc.Transform.LookTo(-Vector3.UnitX);
        Cast(50100020);
        long start = Field.FieldTick;
        for (int elapsed = 0; elapsed <= 3000; elapsed += 100) {
            long tick = start + elapsed;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Animation.Update(tick);
            npc.MovementState.Update(tick);
        }
        return npc.Position;
    }

    // No way back up: the dash stops at the edge, on the top. It stepped down into the valley before (x 550, z -750).
    [Test]
    public void ADashOffACliffWithNoWayBack_StopsAtTheEdge() {
        Vector3 end = Dash(withRamp: false);

        Assert.Multiple(() => {
            Assert.That(end.X, Is.InRange(790f, 810f));
            Assert.That(end.Z, Is.EqualTo(0).Within(2));
        });
    }

    // With a slope back up, the same dash steps down into the valley and goes on for its whole length.
    [Test]
    public void ADashOffACliffWithAWayBack_StepsDown() {
        Vector3 end = Dash(withRamp: true);

        Assert.Multiple(() => {
            Assert.That(end.X, Is.InRange(500f, 560f));
            Assert.That(end.Z, Is.EqualTo(-751).Within(2));
        });
    }

    // The same slope back up, for an npc whose AI never walks it: it would not walk back up, so its dash stops at the
    // edge. It stepped down into the valley before and stood there, out of reach of its targets on the top.
    [Test]
    public void ADashOffACliffWithAWayBack_StopsAtTheEdgeForAnNpcThatNeverWalks() {
        Vector3 end = Dash(withRamp: true, walks: false);

        Assert.Multiple(() => {
            Assert.That(end.X, Is.InRange(790f, 810f));
            Assert.That(end.Z, Is.EqualTo(0).Within(2));
        });
    }

    // The same slope back up, for an npc with no AI: nothing tells it never walks, so its dash steps down into the
    // valley as before.
    [Test]
    public void ADashOffACliffWithAWayBack_StepsDownForAnNpcWithNoAi() {
        Vector3 end = Dash(withRamp: true, walks: false, hasAi: false);

        Assert.Multiple(() => {
            Assert.That(end.X, Is.InRange(500f, 560f));
            Assert.That(end.Z, Is.EqualTo(-751).Within(2));
        });
    }

    // A 1-block step with no slope back: an npc that takes step jumps dashes down it (it can jump back up) and goes on
    // for the dash's whole length.
    [Test]
    public void ADashDownAOneBlockStep_StepsDownForAStepJumper() {
        step = true;
        Vector3 end = Dash(WalkerRig);

        Assert.Multiple(() => {
            Assert.That(npc.Navigation!.CanStepJump, Is.True);
            Assert.That(end.X, Is.InRange(500f, 560f));
            Assert.That(end.Z, Is.EqualTo(-150).Within(2));
        });
    }

    // The same step for an npc that takes no step jumps (a boss, a pet, one with no walk): it could not get back up,
    // so its dash stops at the edge. It stepped down before.
    [Test]
    public void ADashDownAOneBlockStep_StopsAtTheEdgeForANonStepJumper() {
        step = true;
        Vector3 end = Dash(Rig);

        Assert.Multiple(() => {
            Assert.That(npc.Navigation!.CanStepJump, Is.False);
            Assert.That(end.X, Is.InRange(790f, 810f));
            Assert.That(end.Z, Is.EqualTo(0).Within(2));
        });
    }
}
