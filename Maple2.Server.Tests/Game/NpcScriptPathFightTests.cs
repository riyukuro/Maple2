using System.Linq;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Caching;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Enum;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// A friendly npc that a trigger's MoveNpc walks along a path fights the monsters that come in its sight, as it does off
// the path. GMS2 retail, Root of Darkness (52000076, script main state 07): the trigger moves Lennon (21900093, friendly
// 1, attack group 2, defense group 1) onto path 2002_AB; box 127 detects him and spawns three 24002994 (friendly 0,
// attack group 1, defense group 2) at about (2700,-750,6449). 0.45 s after they are added Lennon's control rows turn to
// battle at (2550,0,6599), 300 units short of the path's last waypoint, and 0.6 s later he casts 49061011. After the
// fight the script walks him on (MoveNpc 2002_C).
[NonParallelizable]
public class NpcScriptPathFightTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string AiPath = "AI_StateTest.xml";
    private const int AllyId = 21000001;
    private const int MobId = 21000002;

    private FieldNpc ally = null!;
    private FieldNpc mob = null!;

    private void Spawn(float mobDistance, Navigation? navigation = null, bool mobWalks = false) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, navigation ?? TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Maple2.Model.Game.Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        NpcMetadata allyData = AiStateTests.Npc(AllyId);
        allyData = allyData with {
            Basic = allyData.Basic with { Friendly = 1, AttackGroup = 2, DefenseGroup = 1 },
            // It walks its legs (a speed of 0 stands).
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Distance = new NpcMetadataDistance(0, 2500, 300, 300, 2500, 300, 300),
        };
        NpcMetadata mobData = AiStateTests.Npc(MobId);
        mobData = mobData with {
            Basic = mobData.Basic with { Friendly = 0, AttackGroup = 1, DefenseGroup = 2 },
            Stat = mobWalks ? new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], [])
                : mobData.Stat,
            Distance = mobWalks ? new NpcMetadataDistance(0, 500, 300, 300, 500, 300, 300) : new NpcMetadataDistance(0, 100, 300, 300, 100, 300, 300),
        };
        string[] sequences = ["Idle_A", "Walk_A", "Run_A", "Attack_Idle_A"];
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, AiStateTests.NpcTable(sequences, allyData, mobData));
        // Each sequence ends at 1 s, as a model's loop does (NpcWalkChainTests): a walk plays on from its end key.
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model", sequences.Select((name, i) =>
            new AnimationSequenceMetadata(name, (short) (i + 1), 5, [new AnimationKey("end", 1f)])).ToDictionary(sequence => sequence.Name)));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(Field.NpcMetadata, animations);
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(AiPath, [], [], [], [], false, "", "")));
        SetTick(1_000_000);
        test.Session.Player.Position = new Vector3(20000, 0, 0);
        ally = Field.SpawnNpc(allyData, new Vector3(1000, 0, 0), Vector3.Zero)!;
        Assert.That(ally, Is.Not.Null);
        // A two-waypoint loop away from the mob, as 2002_AB (IsLoop true).
        ally.SetPatrolData(new MS2PatrolData("uuid", "MS2PatrolData_2002_AB", false, 1, true, [
            new MS2WayPoint("w1", true, new Vector3(1000, -600, 0), Vector3.Zero, "Run_A", "", 0, false),
            new MS2WayPoint("w2", true, new Vector3(1000, 0, 0), Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);
        Assert.That(ally.OnScriptPath, Is.True);
        mob = Field.SpawnNpc(mobData, new Vector3(1000 + mobDistance, 0, 0), Vector3.Zero)!;
        Assert.That(mob, Is.Not.Null);
        Assert.That(Field.Mobs.ContainsKey(mob.ObjectId), Is.True, "a friendly 0 npc is a monster");
        test.TakeSent();
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    private void Run(int ms) {
        for (int elapsed = 0; elapsed < ms; elapsed += 100) {
            SetTick(Field.FieldTick + 100);
            ally.Update(Field.FieldTick);
        }
    }

    private void RunMob(int ms) {
        for (int elapsed = 0; elapsed < ms; elapsed += 100) {
            SetTick(Field.FieldTick + 100);
            mob.Update(Field.FieldTick);
        }
    }

    private static NpcTask? PatrolLegTask(FieldNpc npc) => (NpcTask?) typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(npc);

    // The velocities of the npc's control blocks in the packets sent (NpcControl: count, then per block its size, object
    // id, flags, position, rotation and velocity, as NpcControlWireTests reads them).
    private static List<Vector3> SentVelocities(IEnumerable<byte[]> packets) {
        var velocities = new List<Vector3>();
        foreach (byte[] raw in packets) {
            var reader = new Maple2.PacketLib.Tools.ByteReader(raw, 0);
            if (reader.Read<Maple2.Server.Core.Constants.SendOp>() != Maple2.Server.Core.Constants.SendOp.NpcControl) {
                continue;
            }
            short count = reader.ReadShort();
            for (int i = 0; i < count; i++) {
                int size = (ushort) reader.ReadShort();
                var block = new Maple2.PacketLib.Tools.ByteReader(reader.ReadBytes(size), 0);
                _ = block.ReadInt();
                _ = block.ReadByte();
                _ = new Vector3(block.ReadShort(), block.ReadShort(), block.ReadShort());
                _ = block.ReadShort();
                velocities.Add(new Vector3(block.ReadShort(), block.ReadShort(), block.ReadShort()));
            }
        }
        return velocities;
    }

    private static MS2PatrolData CutOffPath(Vector3 goal) => new("uuid-c", "MS2PatrolData_2002_C", false, 1, false, [
        new MS2WayPoint("c1", true, goal, Vector3.Zero, "Run_A", "", 0, false),
    ]);

    // Where the patrol leg on its way goes (null: no leg).
    private Vector3? LegGoal() => typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(ally) switch {
        MovementState.NpcMoveToTask move => move.Position,
        MovementState.NpcFlyToTask fly => fly.Position,
        _ => null,
    };

    private NpcTask? IdleTask() => (NpcTask?) typeof(FieldNpc).GetField("idleTask", Any)!.GetValue(ally);

    // The path the trigger moves the npc on with after the fight (as 2002_C): one way, away from the loop.
    private static MS2PatrolData PathC() => new("uuid-c", "MS2PatrolData_2002_C", false, 1, false, [
        new MS2WayPoint("c1", true, new Vector3(2000, 600, 0), Vector3.Zero, "Run_A", "", 0, false),
        new MS2WayPoint("c2", true, new Vector3(3000, 600, 0), Vector3.Zero, "Run_A", "", 0, false),
    ]);

    // Two flat parts at height 0 that no path joins: map x -2000 to 1500 and 2000 to 3000, y -2000 to 2000 (navmesh
    // units are map units / 100; the map's -y is the navmesh's z).
    // partA: part A's x range in cells of 10 map units from map x -2000 (0 to 350 = -2000 to 1500).
    private static Navigation TwoPartNavigation(ushort partAFrom = 0, ushort partATo = 350) {
        const int none = 0xffff;
        var option = new DtNavMeshCreateParams {
            verts = [partAFrom, 0, 0, partAFrom, 0, 400, partATo, 0, 400, partATo, 0, 0, 400, 0, 0, 400, 0, 400, 500, 0, 400, 500, 0, 0],
            vertCount = 8,
            polys = [0, 1, 2, 3, none, none, none, none, none, none, none, none, 4, 5, 6, 7, none, none, none, none, none, none, none, none],
            polyAreas = [0, 0],
            polyFlags = [1, 1],
            polyCount = 2,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.5f,
            walkableClimb = 0.5f,
            bmin = new RcVec3f(-20, 0, -20),
            bmax = new RcVec3f(30, 1, 20),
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
        return TriggerHallGameTests.MeshNavigation(option);
    }

    // The monster spawned out of the ally's sight (Spawn(6000)) comes in sight beside it.
    private void MobComesInSight() => mob.Position = ally.Position + new Vector3(400, 0, 0);

    private void EndTheFight() {
        Assert.That(ally.BattleState.Target, Is.SameAs(mob));
        // The field's scheduler does not run here: the monster leaves the field as RemoveNpcNow takes it out.
        Assert.That(Field.Mobs.TryRemove(mob.ObjectId, out _), Is.True);
    }

    // The monster spawns in the ally's sight while the ally walks the script's loop: the ally takes it as its target.
    // Before, the ally held to the path (no monster search, a monster target let go of) and never fought.
    [Test]
    public void FriendlyOnScriptPath_TakesAMonsterInSight() {
        Spawn(400);
        Run(2000);
        Assert.That(ally.BattleState.Target, Is.SameAs(mob));
        Assert.That(ally.BattleState.InBattle, Is.True);
        Assert.That(ally.OnScriptPath, Is.True, "the script's path is kept for after the fight");
    }

    // A monster target the ally already has is kept while it is on the script's path.
    [Test]
    public void FriendlyOnScriptPath_KeepsItsMonsterTarget() {
        Spawn(400);
        ally.BattleState.ForceTarget(mob);
        Run(1000);
        Assert.That(ally.BattleState.Target, Is.SameAs(mob));
    }

    // Once the monster is gone the ally leaves the battle and walks on along the script's path, not back to its spawn.
    [Test]
    public void FriendlyOnScriptPath_WalksOnAlongThePathAfterTheFight() {
        Spawn(400);
        Run(2000);
        EndTheFight();
        Run(3000);
        Assert.That(ally.BattleState.InBattle, Is.False);
        Assert.That(ally.OnScriptPath, Is.True);
        Assert.That(ally.Patrol?.Name, Is.EqualTo("MS2PatrolData_2002_AB"));
        // The fight cut the first leg (to w1) short: the walk on goes to w1, not past it back to w2 where it came from.
        Assert.That(LegGoal(), Is.EqualTo(new Vector3(1000, -600, 0)), "the cut leg's waypoint");
        Assert.That(typeof(FieldNpc).GetField("hasBeenBattling", Any)!.GetValue(ally), Is.EqualTo(false), "no walk back to the spawn");
    }

    // The trigger moves the ally onto a new path while it fights: after the fight it walks the new path.
    [Test]
    public void FriendlyOnScriptPath_MoveNpcDuringFight_StartsNewPathAfterFight() {
        Spawn(400);
        Run(2000);
        Assert.That(ally.BattleState.InBattle, Is.True);
        ally.SetPatrolData(PathC(), byScript: true);
        Run(1000);
        Assert.That(ally.BattleState.Target, Is.SameAs(mob), "the new path does not end the fight");
        EndTheFight();
        Run(3000);
        Assert.That(ally.BattleState.InBattle, Is.False);
        Assert.That(ally.Patrol?.Name, Is.EqualTo("MS2PatrolData_2002_C"));
        Assert.That(LegGoal(), Is.EqualTo(new Vector3(2000, 600, 0)), "the new path's first leg");
    }

    // The trigger moves the ally onto a new path right after the fight, while the leg the old loop started after the
    // fight runs: the old leg stops and the new path's first leg starts on the next update. 52000076: the trigger moves
    // Lennon onto 2002_C 100-200 ms after the last monster dies. Before, the old leg ran to its waypoint first (Lennon
    // ran back up the stairs to the loop's waypoint, then turned around).
    [Test]
    public void FriendlyOnScriptPath_MoveNpcRightAfterFight_CancelsStaleLeg() {
        Spawn(400);
        Run(2000);
        EndTheFight();
        Run(3000);
        Assert.That(ally.BattleState.InBattle, Is.False);
        NpcTask? oldLeg = IdleTask();
        Assert.That(oldLeg, Is.Not.Null);
        Assert.That(oldLeg!.IsDone, Is.False, "a leg of the old loop runs");
        ally.SetPatrolData(PathC(), byScript: true);
        Run(100);
        Assert.That(oldLeg.Status, Is.EqualTo(NpcTaskStatus.Cancelled), "the old loop's leg stops");
        Assert.That(LegGoal(), Is.EqualTo(new Vector3(2000, 600, 0)), "the new path's first leg");
        Assert.That(IdleTask(), Is.Not.SameAs(oldLeg));
    }

    // A fight cuts a leg of the loop short before its waypoint: after the fight the ally walks on to that waypoint, not
    // past it to the next one (on 2002_AB, back where it came from).
    [Test]
    public void FriendlyOnScriptPath_LegCutByFight_ResumesToItsWaypoint() {
        Spawn(6000);
        Run(1000);
        Assert.That(LegGoal(), Is.EqualTo(new Vector3(1000, -600, 0)), "the first leg runs");
        Assert.That(ally.Position.Y, Is.LessThan(-10).And.GreaterThan(-570), "part way along the leg");
        MobComesInSight();
        Run(2000);
        Assert.That(ally.BattleState.InBattle, Is.True);
        EndTheFight();
        Run(300);
        Assert.That(ally.BattleState.InBattle, Is.False);
        Assert.That(ally.Patrol?.Name, Is.EqualTo("MS2PatrolData_2002_AB"));
        Assert.That(LegGoal(), Is.EqualTo(new Vector3(1000, -600, 0)), "the cut leg's waypoint");
    }

    // A one-way script path of one waypoint (IsLoop false), its only leg cut short by a fight: the npc stays on the path
    // through the fight, walks on to the waypoint after it and the path ends there. Before, the path ended as the leg
    // started, so the npc was off the path in the fight and walked back toward its spawn after it.
    [Test]
    public void FriendlyOnOneWayScriptPath_InterruptedLastLeg_ResumesAndEnds() {
        Spawn(6000);
        var end = new Vector3(1000, -1500, 0);
        ally.SetPatrolData(new MS2PatrolData("uuid-e", "MS2PatrolData_2002_E", false, 1, false, [
            new MS2WayPoint("e1", true, end, Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);
        Run(1000);
        Assert.That(LegGoal(), Is.EqualTo(end), "the only leg runs");
        Assert.That(ally.Position.Y, Is.LessThan(-10).And.GreaterThan(-1470), "part way along the leg");
        MobComesInSight();
        Run(2000);
        Assert.That(ally.BattleState.InBattle, Is.True);
        Assert.That(ally.OnScriptPath, Is.True, "the path is kept through the fight");
        EndTheFight();
        Run(300);
        Assert.That(ally.BattleState.InBattle, Is.False);
        Assert.That(LegGoal(), Is.EqualTo(end), "the cut leg's waypoint");
        Run(30000);
        Assert.That(Vector2.Distance(new Vector2(ally.Position.X, ally.Position.Y), new Vector2(end.X, end.Y)), Is.LessThan(50), "at the path's end");
        Assert.That(ally.Patrol, Is.Null, "the path ended");
        Assert.That(typeof(FieldNpc).GetField("hasBeenBattling", Any)!.GetValue(ally), Is.EqualTo(false), "no walk back to the spawn");
    }

    // A script path's waypoint on a part of the mesh no path reaches from the npc (52000076_qd: Lennon's fight spot after
    // the first wave and MS2PatrolData2002_C below the stem blocks): the npc walks on its own part to the point nearest
    // the waypoint and flies only the rest from there. Before, the whole leg flew in a straight line from where the npc
    // stood, through whatever lay between.
    [Test]
    public void FriendlyOnScriptPath_CutOffWaypoint_WalksToTheEdgeThenFliesTheRest() {
        Spawn(6000, TwoPartNavigation());
        var goal = new Vector3(2600, 600, 0);
        ally.SetPatrolData(new MS2PatrolData("uuid-c", "MS2PatrolData_2002_C", false, 1, false, [
            new MS2WayPoint("c1", true, goal, Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);
        Assert.That(ally.Navigation!.GoalCutOff(goal), Is.True, "the waypoint is on the other part");
        Run(300);
        Assert.That(typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(ally), Is.InstanceOf<MovementState.NpcMoveToTask>(), "the leg walks first");
        Vector3? flightStart = null;
        for (int i = 0; i < 400 && flightStart is null; i++) {
            Assert.That(ally.Position.X, Is.LessThanOrEqualTo(1510), "the walk stays on the npc's own part");
            Run(100);
            if (typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(ally) is MovementState.NpcFlyToTask fly) {
                Assert.That(fly.Position, Is.EqualTo(goal), "the flight goes to the waypoint");
                flightStart = ally.Position;
            }
        }
        Assert.That(flightStart, Is.Not.Null, "the rest is flown");
        Assert.That(Vector2.Distance(new Vector2(flightStart!.Value.X, flightStart.Value.Y), new Vector2(1500, 600)), Is.LessThan(60),
            "the flight starts at the edge nearest the waypoint");
        Run(20000);
        Assert.That(Vector2.Distance(new Vector2(ally.Position.X, ally.Position.Y), new Vector2(goal.X, goal.Y)), Is.LessThan(50), "at the waypoint");
        Assert.That(ally.Patrol, Is.Null, "the path ended");
    }

    // As above, with a wall standing across the flight from the edge (from (1500, 600) to the waypoint) and beside the
    // straight one from the npc's spot (02000388_bf's MS2PatrolData_2005: a ledge whose wall the short flight up runs
    // through): the whole leg flies straight, as before.
    [Test]
    public void FriendlyOnScriptPath_CutOffWaypoint_WallPastTheEdge_FliesStraight() {
        Navigation navigation = TwoPartNavigation();
        navigation.Collision = new FieldCollision([(14, 4, 0), (14, 4, 1), (14, 4, 2)], [], []);
        Spawn(6000, navigation);
        var goal = new Vector3(2600, 600, 0);
        Assert.That(navigation.Collision.Blocked(new Vector3(1500, 600, 0), goal, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY,
            AgentNavigation.WALL_STEP, out _), Is.True, "the wall stands across the flight from the edge");
        Assert.That(navigation.Collision.Blocked(ally.Position, goal, AgentNavigation.WALL_RADIUS, AgentNavigation.WALL_BODY,
            AgentNavigation.WALL_STEP, out _), Is.False, "and beside the one from the npc");
        ally.SetPatrolData(new MS2PatrolData("uuid-c", "MS2PatrolData_2002_C", false, 1, false, [
            new MS2WayPoint("c1", true, goal, Vector3.Zero, "Run_A", "", 0, false),
        ]), byScript: true);
        Run(300);
        Assert.That(typeof(FieldNpc).GetField("patrolLegTask", Any)!.GetValue(ally), Is.InstanceOf<MovementState.NpcFlyToTask>(), "the leg flies");
        Run(20000);
        Assert.That(Vector2.Distance(new Vector2(ally.Position.X, ally.Position.Y), new Vector2(goal.X, goal.Y)), Is.LessThan(50), "at the waypoint");
    }

    // The npc stands at the edge of its part nearest the cut-off waypoint (part A ends 20 past it): a walk there would
    // shorten the flight by less than WaypointReach, so the leg flies at once. Before, a walk of next to no length and
    // its stop came first.
    [Test]
    public void FriendlyOnScriptPath_CutOffWaypoint_AtTheEdge_FliesAtOnce() {
        Spawn(6000, TwoPartNavigation(290, 302));
        var goal = new Vector3(2600, 0, 0);
        ally.SetPatrolData(CutOffPath(goal), byScript: true);
        Assert.That(ally.Navigation!.GoalCutOff(goal), Is.True, "the waypoint is on the other part");
        Assert.That(ally.Navigation.CutOffEnd(goal) is { } edge && Vector3.Distance(edge, goal) > Vector3.Distance(ally.Position, goal) - 30,
            Is.True, "the edge is no nearer the waypoint by WaypointReach");
        Run(300);
        Assert.That(PatrolLegTask(ally), Is.InstanceOf<MovementState.NpcFlyToTask>(), "the leg flies");
        Run(20000);
        Assert.That(Vector2.Distance(new Vector2(ally.Position.X, ally.Position.Y), new Vector2(goal.X, goal.Y)), Is.LessThan(50), "at the waypoint");
    }

    // A monster on a script path (friendly 0: after a fight it walks home, not on along the path) walks to the edge of
    // its part toward a cut-off waypoint; it takes a friendly npc beside it as its target and the fight cuts the walk. After the fight and the
    // walk home, the leg starts with a walk to the edge again. Before, the next leg took the old walk as done and flew
    // the whole way from the spawn, the straight flight through whatever lay between.
    [Test]
    public void MonsterOnScriptPath_EdgeWalkCutByFight_WalksToTheEdgeAgain() {
        Spawn(-2000, TwoPartNavigation(), mobWalks: true);
        ally.Position = new Vector3(10000, 10000, 0);
        // The foe: a friendly npc of its own (the ally's object id is the test player's too, so a target by id finds the player).
        FieldNpc guard = Field.SpawnNpc(ally.Value.Metadata, new Vector3(10000, 10000, 0), Vector3.Zero)!;
        Assert.That(Field.Players.ContainsKey(guard.ObjectId), Is.False);
        var goal = new Vector3(2600, 600, 0);
        Assert.That(mob.Navigation!.GoalCutOff(goal), Is.True, "the waypoint is on the other part");
        mob.SetPatrolData(CutOffPath(goal), byScript: true);
        RunMob(1000);
        NpcTask? edgeWalk = PatrolLegTask(mob);
        Assert.That(edgeWalk, Is.InstanceOf<MovementState.NpcMoveToTask>(), "the leg walks to the edge first");
        Assert.That(mob.Position.X, Is.GreaterThan(-990).And.LessThan(1400), "part way along the walk");
        guard.Position = mob.Position + new Vector3(50, 0, 0);
        mob.BattleState.ForceTarget(guard);
        RunMob(1000);
        Assert.That(mob.BattleState.Target, Is.SameAs(guard), "the monster fights the npc");
        Assert.That(mob.BattleState.InBattle, Is.True);
        Assert.That(edgeWalk!.IsDone, Is.True, "the fight cut the walk");
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.IsDead), Any)!.SetValue(guard, true);
        guard.Position = new Vector3(10000, 10000, 0);
        NpcTask? nextLeg = null;
        for (int i = 0; i < 300 && nextLeg is null; i++) {
            RunMob(100);
            if (PatrolLegTask(mob) is { } leg && !ReferenceEquals(leg, edgeWalk) && !mob.BattleState.InBattle) {
                nextLeg = leg;
            }
        }
        Assert.That(nextLeg, Is.Not.Null, "the leg starts again after the fight");
        Assert.That(nextLeg, Is.InstanceOf<MovementState.NpcMoveToTask>(), "it walks to the edge again");
    }

    // The walk to the edge goes into the flight without a stop: no control block between them stands the npc still
    // (vel 0), and the walk is not slowed down for a waypoint stop (WillStopAtPatrolWaypoint).
    [Test]
    public void FriendlyOnScriptPath_CutOffWaypoint_NoStopBetweenWalkAndFlight() {
        Spawn(6000, TwoPartNavigation());
        var goal = new Vector3(2600, 600, 0);
        ally.SetPatrolData(CutOffPath(goal), byScript: true);
        var velocities = new List<Vector3>();
        bool flying = false;
        for (int i = 0; i < 400 && !(flying && ally.Position.X > 1800); i++) {
            Run(100);
            velocities.AddRange(SentVelocities(test.TakeSent()));
            if (PatrolLegTask(ally) is MovementState.NpcMoveToTask walk && ally.MovementState.IsActiveWalk(walk)) {
                Assert.That(ally.WillStopAtPatrolWaypoint, Is.False, "the walk to the edge does not slow for a stop");
            }
            flying |= PatrolLegTask(ally) is MovementState.NpcFlyToTask;
        }
        Assert.That(flying, Is.True, "the rest is flown");
        int firstMoving = velocities.FindIndex(v => v.LengthSquared() > 1);
        Assert.That(firstMoving, Is.GreaterThanOrEqualTo(0), "the walk went out");
        Assert.That(velocities.Skip(firstMoving).Where(v => v.LengthSquared() <= 1), Is.Empty, "no stop block before the flight is under way");
    }
}
