using System.Collections.Generic;
using System.Linq;
using System;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model.ActorStateComponent;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// How an npc's walks follow one another, as the clients see them: each NpcControl block gives the velocity the client
// moves the npc by until the next (CNpc::ApplySyncBlock), so a tick with the npc stopped between two walks is a stop
// block, and the client plays the stand for a moment and then starts the walk over.
// KMS2, field 02000117 (mobs 21000014, 21000062, 21000237, with Idle_A and Walk_A routines): after a walk stops the
// mob stands 1.2 s or more (14 of 6,290 stops are followed by a walk within 0.2 s), and a chasing mob runs on to its
// target (3 halts in 846 run entries).
[NonParallelizable]
public class NpcWalkChainTests : NpcCastFixture {
    // The field updates every 15 ms (FieldManager's loop).
    private const int Step = 15;
    // One loop of the 5 s idle and the 200 ms roll after it, 5.2 s, ends at the first update past it.
    private const int IdleLoop = (5200 + Step - 1) / Step * Step;
    private static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];
    // Each sequence ends at 1 s, as a model's loop does: a walk plays its sequence over from the end key.
    private static readonly Dictionary<string, (string Name, float Time)[]> EndKeys =
        Walker.ToDictionary(name => name, _ => new[] { ("end", 1f) });

    // The npc's velocity at each step of the field's update for the given ms; the player moves by playerStep each step.
    // Gaps, when given, gets the npc's distance to the player at each step.
    // Sent, when given, gets the velocity of each control block the field sent, with the step it went out at.
    private List<Vector3> Run(long ms, Vector3 playerStep = default, List<float>? gaps = null, List<(int Step, Vector3 Velocity)>? sent = null) {
        var velocities = new List<Vector3>();
        test.TakeSent();
        for (long t = 0; t < ms; t += Step) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, Field.FieldTick + Step);
            test.Session.Player.Position += playerStep;
            npc.Update(Field.FieldTick);
            velocities.Add(npc.MovementState.Velocity);
            gaps?.Add(Vector3.Distance(npc.Position, test.Session.Player.Position));
            if (sent != null && Sent(SendOp.NpcControl, out _) > 0) {
                sent.Add((velocities.Count - 1, npc.MovementState.Velocity));
            }
        }
        return velocities;
    }

    // Each stop between two walks: how many ms the npc stood before it moved again.
    private static List<long> Stands(List<Vector3> velocities) {
        var stands = new List<long>();
        int stoppedAt = -1;
        for (int i = 1; i < velocities.Count; i++) {
            bool moving = velocities[i].LengthSquared() > 1;
            bool wasMoving = velocities[i - 1].LengthSquared() > 1;
            if (wasMoving && !moving) {
                stoppedAt = i;
            } else if (!wasMoving && moving && stoppedAt >= 0) {
                stands.Add((long) (i - stoppedAt) * Step);
                stoppedAt = -1;
            }
        }
        return stands;
    }

    // The npc leaves its battle and looks for no other target.
    private void EndBattle() {
        npc.BattleState.CanBattle = false;
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
    }

    // A mob whose only routine is Walk_A (out of battle) walks to a random point of its move area, stands, and walks
    // again: it never starts its next walk on the tick after one ends.
    [Test]
    public void Wander_StandsAfterEachWalk() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();

        List<long> stands = Stands(Run(30_000));

        Assert.That(stands, Is.Not.Empty, "the npc walked more than once");
        Assert.That(stands, Has.All.GreaterThanOrEqualTo(1000), "the npc stands a second after each walk");
    }

    // A friendly npc (a town npc) follows the same post-walk stand and Idle_A-loop standby rules as field mobs:
    // on the original server TownFriendly Standby/Idle_A p50 is 1.96 loops (2.81 s) in KMS2 and 1.97 loops (2.46 s) in GMS2.
    [Test]
    public void Wander_FriendlyNpc_StandsAfterEachWalk() {
        NpcMetadata metadata = AiStateTests.Npc(CasterId);
        CasterMetadata = metadata with {
            Basic = metadata.Basic with { Friendly = 1 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();

        List<long> stands = Stands(Run(30_000));

        Assert.That(stands, Is.Not.Empty, "the friendly npc walked more than once");
        Assert.That(stands, Has.All.GreaterThanOrEqualTo(1000), "the friendly npc stands after each walk");
    }

    [Test]
    public void Wander_FriendlyNpc_StandsWholeIdleLoops() {
        NpcMetadata metadata = AiStateTests.Npc(CasterId);
        CasterMetadata = metadata with {
            Basic = metadata.Basic with { Friendly = 1 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 5000), new NpcAction("Walk_A", 5000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();

        List<long> stands = Stands(Run(120_000));

        Assert.That(stands, Is.Not.Empty, "the friendly npc stood between walks");
        Assert.That(stands.Select(stand => (stand + 2 * Step) % IdleLoop), Has.All.LessThanOrEqualTo(10 * Step), "each friendly stand is whole loops of 5.2 s");
    }

    // A patrolling friendly npc still walks around corners without an arrive animation (NextWaypoint runs before the wander stand).
    [Test]
    public void Patrol_FriendlyNpc_CornersWithoutArrive_SendNoStop() {
        NpcMetadata metadata = AiStateTests.Npc(CasterId);
        CasterMetadata = metadata with {
            Basic = metadata.Basic with { Friendly = 2 },
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_FriendlyTest", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(1300, 0, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w2", true, new Vector3(1300, 300, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w3", true, new Vector3(1000, 300, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w4", true, new Vector3(1000, 0, 0), Vector3.Zero, "", "", 0, false),
        ]));

        var sent = new List<(int Step, Vector3 Velocity)>();
        List<Vector3> velocities = Run(20_000, sent: sent);
        int headings = sent.Select(block => block.Velocity).Where(velocity => velocity.LengthSquared() > 1)
            .Select(velocity => (Math.Sign(MathF.Round(velocity.X)), Math.Sign(MathF.Round(velocity.Y)))).Distinct().Count();

        Assert.That(headings, Is.GreaterThanOrEqualTo(3), "the patrolling friendly npc walked around several corners");
        Assert.That(Stands(sent.Select(block => block.Velocity).ToList()), Is.Empty, "no stop block at a corner");
        Assert.That(Stands(velocities), Has.All.LessThanOrEqualTo(3 * Step), "the next leg starts within a few updates");
    }

    // A stand lasts whole loops of the idle sequence, each followed by the 200 ms roll of the next routine: here Idle_A
    // lasts 5 s (the rig's sequences), so the npc stands 5.2 s, 10.4 s, ... after a walk.
    [Test]
    public void Wander_StandsWholeIdleLoops() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 5000), new NpcAction("Walk_A", 5000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();

        List<long> stands = Stands(Run(120_000));

        Assert.That(stands, Is.Not.Empty, "the npc walked more than once");
        // Within a few field updates: the walk's end, the roll and the next walk's start each take an update.
        Assert.That(stands.Select(stand => (stand + 2 * Step) % IdleLoop), Has.All.LessThanOrEqualTo(10 * Step), "each stand is whole loops of 5.2 s");
    }

    // KMS2 02000117 models: the minipig's Idle_A (1.0 s) stands 1.2 s a loop, the wolf's (1.466667 s) 1.666 s; a model
    // without the sequence stands 1 s.
    [Test]
    public void StandMs_IsOneLoopOfTheSequenceAndTheRoll() {
        var animations = new Dictionary<string, AnimationSequenceMetadata> {
            ["Idle_A"] = new("Idle_A", 7, 1f, []),
            ["Idle_B"] = new("Idle_B", 2, 1.466667f, []),
        };

        Assert.That(FieldNpc.StandMs(animations, ""), Is.EqualTo(1200));
        Assert.That(FieldNpc.StandMs(animations, "Idle_B"), Is.EqualTo(1666));
        Assert.That(FieldNpc.StandMs(new Dictionary<string, AnimationSequenceMetadata>(), ""), Is.EqualTo(1000));
    }

    // The idle plays at the model's AniSpeed, so one loop lasts Time / AniSpeed; a sequence with no time (0, or not a
    // number) and an AniSpeed of 0 never give a stand of 0 ms or less.
    [Test]
    public void StandMs_ModelAniSpeed_AndBadTimes() {
        var animations = new Dictionary<string, AnimationSequenceMetadata> {
            ["Idle_A"] = new("Idle_A", 7, 1f, []),
            ["Idle_Z"] = new("Idle_Z", 3, 0f, []),
            ["Idle_N"] = new("Idle_N", 4, float.NaN, []),
        };

        Assert.That(FieldNpc.StandMs(animations, "", 2f), Is.EqualTo(700));
        Assert.That(FieldNpc.StandMs(animations, "", 0.5f), Is.EqualTo(2200));
        Assert.That(FieldNpc.StandMs(animations, "", 0f), Is.EqualTo(1200));
        Assert.That(FieldNpc.StandMs(animations, "Idle_Z"), Is.EqualTo(1000));
        Assert.That(FieldNpc.StandMs(animations, "Idle_N"), Is.EqualTo(1000));
    }

    // A mob tracing a target that walks away runs after it without a stop until the target is within the trace's till.
    [Test]
    public void Chase_MovingTarget_RunsOnWithoutStops() {
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [
                new TraceNode("trace", [], 30000, 0, "", 0, 200, 0, 0, false),
                new StandbyNode("standby", [], 100, 0, "", Vector3.Zero, 1, 0, 0, false),
            ], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));
        test.Session.Player.Position = new Vector3(-200, 0, 0);

        // The npc (speed 100) starts 1200 from the player, who walks away at 40 a second: it is within 200 at about
        // 17 s. Before, the walk ended at about 10 s where the player first stood, 600 short of the player.
        var gaps = new List<float>();
        List<Vector3> velocities = Run(22_000, new Vector3(-40f * Step / 1000, 0, 0), gaps);
        int firstMove = velocities.FindIndex(velocity => velocity.LengthSquared() > 1);
        int firstStop = velocities.FindIndex(Math.Max(firstMove, 0), velocity => velocity.LengthSquared() <= 1);

        Assert.That(firstMove, Is.GreaterThanOrEqualTo(0), "the npc runs after the player");
        Assert.That(firstStop, Is.GreaterThan(firstMove), "the npc stops once it caught up");
        Assert.That(gaps[firstStop], Is.LessThan(250), "its first stop is with the player in reach");
    }

    // The default AI of field mobs (AI_Default.xml) chases with traces of 4 s, each followed by a standby of 10 or
    // 100 ms before the next trace. KMS2 02000117: chases of over 4 s run on through the trace's end without a stop
    // (the block at 4 s keeps the run velocity, 8 of 130 run stretches last 4 to 6.1 s). Here the traces last 1 s:
    // the client gets no stop block between two traces before the npc caught up.
    [Test]
    public void Chase_TraceLimits_SendNoStopBetweenTraces() {
        StartCaster(Walker, EndKeys);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.AiTable(
            new AiMetadata("AI_StateTest.xml", [], [
                new TraceNode("trace", [
                    new SelectNode("select", [
                        new StandbyNode("standby", [], 10, 100, "", Vector3.Zero, 1, 0, 0, false),
                        new StandbyNode("standby", [], 100, 100, "", Vector3.Zero, 1, 0, 0, false),
                    ], [100, 100], false),
                ], 1000, 0, "", 0, 200, 0, 0, false),
            ], [], [])));
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.AiState))!.SetValue(npc, new AiState(npc, "AI_StateTest.xml"));
        test.Session.Player.Position = new Vector3(-200, 0, 0);

        var gaps = new List<float>();
        var sent = new List<(int Step, Vector3 Velocity)>();
        Run(22_000, new Vector3(-40f * Step / 1000, 0, 0), gaps, sent);
        int caught = gaps.FindIndex(gap => gap < 250);
        List<long> halts = Stands(sent.Where(block => block.Step < caught).Select(block => block.Velocity).ToList());

        Assert.That(caught, Is.GreaterThan(5000 / Step), "the npc chased through several traces");
        Assert.That(halts, Is.Empty, "no stop block between two traces");
    }

    // A looping patrol around a 300 square from the npc's spawn; the second corner plays the given arrive animation.
    private void StartPatrol(string arriveAnimation) {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_Test", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(1300, 0, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w2", true, new Vector3(1300, 300, 0), Vector3.Zero, "", arriveAnimation, 2000, false),
            new MS2WayPoint("w3", true, new Vector3(1000, 300, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w4", true, new Vector3(1000, 0, 0), Vector3.Zero, "", "", 0, false),
        ]));
    }

    // KMS2 02000138, patrol npcs 11000226, 11000227 and 11000228: 1 halt in 6,058 moving blocks. A waypoint without an
    // arrive animation is walked around: the client gets the new heading, no stop block.
    [Test]
    public void Patrol_CornersWithoutArrive_SendNoStop() {
        StartPatrol("");

        var sent = new List<(int Step, Vector3 Velocity)>();
        List<Vector3> velocities = Run(20_000, sent: sent);
        int headings = sent.Select(block => block.Velocity).Where(velocity => velocity.LengthSquared() > 1)
            .Select(velocity => (Math.Sign(MathF.Round(velocity.X)), Math.Sign(MathF.Round(velocity.Y)))).Distinct().Count();

        Assert.That(headings, Is.GreaterThanOrEqualTo(3), "the npc walked around several corners");
        Assert.That(Stands(sent.Select(block => block.Velocity).ToList()), Is.Empty, "no stop block at a corner");
        Assert.That(Stands(velocities), Has.All.LessThanOrEqualTo(3 * Step), "the next leg starts within a few updates");
    }

    // A patrol leg searched its path twice: once to see whether a path exists and once more when the walk started (the
    // first was thrown away). The walk makes the path alone: one search per waypoint. The first second of the patrol
    // takes the first leg only (the way to the first waypoint is 300 long, at 100 a second).
    [Test]
    public void Patrol_NextWaypoint_SearchesThePathOnce() {
        StartPatrol("");

        AgentNavigation.SmoothPathCalls = 0;
        List<Vector3> velocities = Run(1000);

        Assert.That(velocities.Any(velocity => velocity.LengthSquared() > 1), Is.True, "the first leg is walked");
        Assert.That(AgentNavigation.SmoothPathCalls, Is.EqualTo(1), "path searches for one waypoint");
    }

    private object? IdleTask() => typeof(FieldNpc).GetField("idleTask", Any)!.GetValue(npc);

    private object? PatrolLegTask() => typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(npc);

    // The walk makes the path when it starts, after the leg was queued: a leg whose search finds no path (a waypoint
    // the mesh query rejects) is seen as failed on the next update, which stands, as before the search moved into the
    // walk. It is not queued again every tick.
    [Test]
    public void Patrol_LegWithNoPath_StandsInsteadOfRetryingEveryTick() {
        StartPatrol("");
        // A first waypoint the navmesh query rejects: no path, and not off the mesh either (that leg flies).
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_Test", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(float.NaN, 0, 0), Vector3.Zero, "", "", 0, false),
            new MS2WayPoint("w2", true, new Vector3(1300, 300, 0), Vector3.Zero, "", "", 0, false),
        ]));

        var legs = new HashSet<object>(ReferenceEqualityComparer.Instance);
        List<Vector3> velocities = [];
        for (int i = 0; i < 1000 / Step; i++) {
            velocities.AddRange(Run(Step));
            if (PatrolLegTask() is { } leg) {
                legs.Add(leg);
            }
        }

        Assert.That(velocities.All(velocity => velocity.LengthSquared() <= 1), Is.True, "the npc does not walk");
        Assert.That(legs.Count, Is.LessThanOrEqualTo(2), "legs queued in one second");
        Assert.That(IdleTask(), Is.InstanceOf<MovementState.NpcStandbyTask>(), "the npc stands");
    }

    // A one-way path whose last leg finds no path plays no arrive animation at its end.
    [Test]
    public void Patrol_LastLegWithNoPath_PlaysNoEndArrive() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_Test", false, 1, false, [
            new MS2WayPoint("w1", true, new Vector3(float.NaN, 0, 0), Vector3.Zero, "", "Idle_A", 2000, false),
        ]));

        Run(500);

        Assert.That(IdleTask(), Is.Not.InstanceOf<MovementState.NpcEmoteTask>(), "no arrive animation after a leg that never walked");
        Assert.That(npc.Patrol, Is.Null, "the one-way path ended");
    }

    // A loop of one waypoint (or of waypoints on one spot): once the npc is there each leg ends on the update it starts,
    // so a corner hold renewed by every leg would keep the stop from the client for good, and the client would move the
    // npc on by the last block's velocity. The hold is taken once per stop: the stop block goes out after one period.
    [Test]
    public void Patrol_LegsEndingOnTheSpot_StopStillGoesOut() {
        CasterMetadata = AiStateTests.Npc(CasterId) with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 100, 200, [new NpcAction("Idle_A", 10000)], 600, ""),
        };
        StartCaster(Walker, EndKeys);
        EndBattle();
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_Test", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(1300, 0, 0), Vector3.Zero, "", "", 0, false),
        ]));

        var sent = new List<(int Step, Vector3 Velocity)>();
        List<Vector3> velocities = Run(20_000, sent: sent);
        int lastMove = velocities.FindLastIndex(velocity => velocity.LengthSquared() > 1);

        Assert.That(lastMove, Is.GreaterThanOrEqualTo(0).And.LessThan(velocities.Count - 1000 / Step), "the npc walked to the waypoint and stopped there");
        Assert.That(sent.Any(block => block.Step > lastMove && block.Velocity.LengthSquared() <= 1), Is.True, "a stop block went out after the walk");
        Assert.That(sent[^1].Velocity.LengthSquared(), Is.LessThanOrEqualTo(1), "the last block has the npc standing");
    }

    // A waypoint with an arrive animation still stands for it.
    [Test]
    public void Patrol_ArriveAnimation_StillStands() {
        StartPatrol("Idle_A");

        List<long> stands = Stands(Run(20_000));

        Assert.That(stands, Has.Some.GreaterThanOrEqualTo(1500), "the npc stands at the waypoint with the arrive animation");
    }

    // A ground leg to a waypoint off the navmesh flies a straight line (FieldNpc.NextWaypoint); the npc faces the way it
    // goes, as on a walked leg. GMS2 retail, Root of Darkness (52000076): Lennon's control rows on the script's path
    // 2002_AB give the heading of the velocity (rotation 270 for velocity (-399,0,0), 214.8 for (-228,328)). Before, a
    // ground fly leg kept the heading the npc had, so on the way back along a loop the npc walked backwards.
    [Test]
    public void Patrol_OffMeshGroundLegs_FaceTheWayTheyGo() {
        StartPatrol("");
        npc.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_2002_AB", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(1000, 3000, 0), Vector3.Zero, "Run_A", "", 0, false),
            new MS2WayPoint("w2", true, new Vector3(1000, 0, 0), Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);

        Assert.That(npc.Navigation!.GoalOffMesh(new Vector3(1000, 3000, 0)), Is.True, "the waypoint is off the mesh");
        int outward = 0, back = 0, facing = 0;
        for (int i = 0; i < 70000 / Step; i++) {
            Vector3 velocity = Run(Step)[0];
            var ground = new Vector2(velocity.X, velocity.Y);
            if (ground.LengthSquared() <= 1) {
                continue;
            }
            if (velocity.Y > 0) {
                outward++;
            } else {
                back++;
            }
            var front = new Vector2(npc.Transform.FrontAxis.X, npc.Transform.FrontAxis.Y);
            if (Vector2.Dot(Vector2.Normalize(front), Vector2.Normalize(ground)) > 0.99f) {
                facing++;
            }
        }

        Assert.That(outward, Is.GreaterThan(0), "the leg out moved");
        Assert.That(back, Is.GreaterThan(0), "the leg back moved");
        Assert.That(facing, Is.EqualTo(outward + back), "each moving step faces its velocity");
    }
}
