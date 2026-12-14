using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Crowd;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Tests.Game;

// A design lab room's navmesh from its cubes (RuntimeNavMesh, FieldManager.RebuildNavigation): npcs take the room's
// stairs and go round its walls once a Start has built the mesh, not before; the field's island and way-back labels
// start again with the new mesh; a cube taken away opens the way at the next Start; a full room builds within its
// budget on a counted clock.
[NonParallelizable]
public class RuntimeNavMeshTests : NpcCastFixture {
    private static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A", "Jump_A"];
    private static readonly Dictionary<string, (string Name, float Time)[]> EndKeys =
        Walker.ToDictionary(name => name, _ => new[] { ("end", 1f) });

    // The room's floor: cells x, y -8..8, one block under z 0 (its top at 0).
    private const int Half = 8;
    private static IEnumerable<(int X, int Y, int Z)> FloorCells() =>
        from x in Enumerable.Range(-Half, 2 * Half + 1) from y in Enumerable.Range(-Half, 2 * Half + 1) select (x, y, -1);

    private static FieldCollision Floor() => new(FloorCells(), [], []);

    // A tower of cells x 3..5, y -1..1, three blocks high (its top at 450), with a stair up to it along x: one block at
    // x 0, two at x 1, three from x 2.
    private static List<(int X, int Y, int Z)> Stairs() {
        var cells = new List<(int X, int Y, int Z)>();
        for (int y = -1; y <= 1; y++) {
            cells.Add((0, y, 0));
            cells.AddRange([(1, y, 0), (1, y, 1)]);
            for (int x = 2; x <= 5; x++) {
                cells.AddRange([(x, y, 0), (x, y, 1), (x, y, 2)]);
            }
        }
        return cells;
    }

    // A wall three blocks high along y at x 0, from y fromY to toY.
    private static List<(int X, int Y, int Z)> Wall(int fromY, int toY) =>
        (from y in Enumerable.Range(fromY, toY - fromY + 1) from z in Enumerable.Range(0, 3) select (0, y, z)).ToList();

    private static DtNavMesh Build(FieldCollision collision) {
        RuntimeNavMesh.Status status = RuntimeNavMesh.Build(collision, () => 0, long.MaxValue, out DtNavMesh? mesh, out _);
        Assert.That(status, Is.EqualTo(RuntimeNavMesh.Status.Built));
        return mesh!;
    }

    protected override Navigation BuildNavigation() => new(Build(Floor()), Floor());

    // A mob that takes 1-block steps (as the stairs need) on the floor at x -600, the field's map collision the floor.
    private void StartWalker() {
        NpcMetadata baseMeta = AiStateTests.Npc(CasterId);
        CasterMetadata = baseMeta with {
            Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
            Action = new NpcMetadataAction(0, 150, 300, [new NpcAction("Walk_A", 10000)], 600, ""),
        };
        SpawnAt = new Vector3(-600, 0, 0);
        StartCaster(Walker, EndKeys);
        typeof(FieldNpc).GetField("<Owner>k__BackingField", Any)!.SetValue(npc, RuntimeHelpers.GetUninitializedObject(typeof(FieldMobSpawn)));
        typeof(FieldManager).GetField("<AccelerationStructure>k__BackingField", Any)!.SetValue(Field,
            new FieldAccelerationStructure { Collision = Floor() });
        Assert.That(npc.Navigation!.CanStepJump, Is.True);
    }

    // A Start: the build off the field thread, then its swap, which the field thread runs at its next update.
    private RuntimeNavMesh.Status Start(IReadOnlyCollection<(int X, int Y, int Z)> cubes) {
        RuntimeNavMesh.Status status = Field.RebuildNavigation(cubes).GetAwaiter().GetResult();
        Field.RunFieldActions();
        return status;
    }

    private List<Vector3> PathTo(Vector3 goal) {
        Assert.That(npc.Navigation!.PathTo(goal), Is.True);
        return npc.Navigation.currentPath!.Select(DotRecastHelper.FromNavMeshSpace).ToList();
    }

    [Test]
    public void StairsTakeTheNpcUpOnlyAfterStart() {
        StartWalker();
        var top = new Vector3(600, 0, 450);
        List<(int X, int Y, int Z)> stairs = Stairs();

        // Placed, not started: the npc's mesh is the bare floor, so the tower top is out of its reach.
        Assert.That(npc.Navigation!.OutOfWalkReach(top), Is.True);
        Assert.That(npc.Navigation.PathTo(top) && npc.Navigation.currentPath!.Select(DotRecastHelper.FromNavMeshSpace).Last().Z > 50, Is.False);

        DtCrowdAgent before = npc.Navigation.agent;
        Assert.That(Start(stairs), Is.EqualTo(RuntimeNavMesh.Status.Built));
        // The npc has an agent on the new crowd, where it stood.
        Assert.That(npc.Navigation.agent, Is.Not.SameAs(before));
        Assert.That(Field.Navigation.Crowd.GetActiveAgents(), Does.Contain(npc.Navigation.agent));
        Assert.That(Vector3.Distance(npc.Navigation.GetAgentPosition() with { Z = 0 }, npc.Position with { Z = 0 }), Is.LessThan(5));

        Assert.That(npc.Navigation.OutOfWalkReach(top), Is.False);
        List<Vector3> path = PathTo(top);
        Assert.That(path[^1].Z, Is.EqualTo(450).Within(60), "the path ends on the tower top");
        Assert.That(Vector2.Distance(new Vector2(path[^1].X, path[^1].Y), new Vector2(top.X, top.Y)), Is.LessThan(50));
        // It climbs: the steps at 150 and 300 are on the way.
        Assert.That(path.Any(point => point.Z is > 100 and < 200), Is.True, "over the first step");
        Assert.That(path.Any(point => point.Z is > 250 and < 350), Is.True, "over the second step");
    }

    [Test]
    public void AWallIsWalkedRoundOnlyAfterStart() {
        StartWalker();
        var goal = new Vector3(600, 0, 0);
        List<(int X, int Y, int Z)> wall = Wall(-4, 4);

        // Not started: the path goes straight through where the wall stands.
        Assert.That(PathTo(goal).Max(point => MathF.Abs(point.Y)), Is.LessThan(50));

        Start(wall);
        List<Vector3> path = PathTo(goal);
        Assert.That(Vector2.Distance(new Vector2(path[^1].X, path[^1].Y), new Vector2(goal.X, goal.Y)), Is.LessThan(50));
        Assert.That(path.Max(point => MathF.Abs(point.Y)), Is.GreaterThan(4.5f * 150), "round an end of the wall");
        for (int i = 1; i < path.Count; i++) {
            Assert.That(Field.Navigation.Collision!.Blocked(path[i - 1] with { Z = 10 }, path[i] with { Z = 10 }, 1, 100, 10, out _), Is.False,
                $"segment {i} runs into the wall");
        }
    }

    [Test]
    public void IslandAndWayBackLabelsStartAgainWithTheNewMesh() {
        StartWalker();
        Navigation navigation = Field.Navigation;
        var left = new Vector3(-600, 0, 0);
        var right = new Vector3(600, 0, 0);
        // Every poly of the bare floor is one island and one way-back part.
        foreach (long polyRef in GroundRefs(navigation.NavMesh!)) {
            Assert.That(navigation.Island(polyRef), Is.EqualTo(1));
            Assert.That(navigation.WayBackPart(polyRef, false), Is.EqualTo(1));
        }

        // A wall across the room: its two sides are labelled apart.
        Start(Wall(-Half, Half));
        Assert.That(Field.Navigation, Is.SameAs(navigation));
        Assert.That(navigation.Island(NearestRef(navigation, left)), Is.Not.EqualTo(navigation.Island(NearestRef(navigation, right))));
        Assert.That(navigation.WayBackPart(NearestRef(navigation, left), false),
            Is.Not.EqualTo(navigation.WayBackPart(NearestRef(navigation, right), false)));
        Assert.That(navigation.WayBackPart(NearestRef(navigation, left), true),
            Is.Not.EqualTo(navigation.WayBackPart(NearestRef(navigation, right), true)), "three blocks high is no step");

        // The wall gone at the next Start: the whole floor is one island and one part again, none left from the wall's.
        Start([]);
        List<long> ground = GroundRefs(navigation.NavMesh!);
        int island = navigation.Island(ground[0]);
        int part = navigation.WayBackPart(ground[0], false);
        int stepPart = navigation.WayBackPart(ground[0], true);
        foreach (long polyRef in ground) {
            Assert.That(navigation.Island(polyRef), Is.EqualTo(island));
            Assert.That(navigation.WayBackPart(polyRef, false), Is.EqualTo(part));
            Assert.That(navigation.WayBackPart(polyRef, true), Is.EqualTo(stepPart));
        }
    }

    [Test]
    public void ACubeTakenAwayOpensTheWayAtTheNextStart() {
        StartWalker();
        var goal = new Vector3(600, 0, 0);
        List<(int X, int Y, int Z)> wall = Wall(-Half, Half);

        Start(wall);
        Assert.That(npc.Navigation!.GoalCutOff(goal), Is.True, "the wall closes the room across");

        // The cubes of one column go: nothing changes until the next Start.
        List<(int X, int Y, int Z)> opened = wall.Where(cell => cell.Y != 0).ToList();
        Assert.That(npc.Navigation.GoalCutOff(goal), Is.True);
        Start(opened);
        Assert.That(npc.Navigation.GoalCutOff(goal), Is.False);
        List<Vector3> path = PathTo(goal);
        Assert.That(Vector2.Distance(new Vector2(path[^1].X, path[^1].Y), new Vector2(goal.X, goal.Y)), Is.LessThan(50));
    }

    [Test]
    public void ANewerStartSupersedesAnOlderOne() {
        StartWalker();
        // Two Starts while every build slot is taken (other rooms building): when the slot comes the older one is not
        // built, and only the newer mesh is swapped in.
        var slots = (SemaphoreSlim) typeof(FieldManager).GetField("NavmeshSlots", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        for (int i = 0; i < FieldManager.NavmeshBuildSlots; i++) {
            Assert.That(slots.Wait(TimeSpan.FromSeconds(30)), Is.True);
        }
        Task<RuntimeNavMesh.Status> first = Field.RebuildNavigation(Wall(-Half, Half));
        Task<RuntimeNavMesh.Status> second = Field.RebuildNavigation([]);
        slots.Release(FieldManager.NavmeshBuildSlots);
        Assert.That((first.GetAwaiter().GetResult(), second.GetAwaiter().GetResult()),
            Is.EqualTo((RuntimeNavMesh.Status.Superseded, RuntimeNavMesh.Status.Built)));
        Field.RunFieldActions();
        Assert.That(npc.Navigation!.GoalCutOff(new Vector3(600, 0, 0)), Is.False, "the older (walled) mesh is not the one used");
    }

    // A full room: 4000 cubes of stairs, walls and towers over the room's bounds. The clock counts 20 ms a call (one
    // call before the build and one before each tile, over the slowest tile measured), so the budget bounds the work,
    // whatever the machine.
    [Test]
    public void AFullRoomBuildsWithinItsBudget() {
        List<(int X, int Y, int Z)> cubes = FullRoom();
        Assert.That(cubes, Has.Count.EqualTo(DesignLabCubes.Cap));
        FieldCollision collision = new FieldCollision().WithCells(cubes);

        long now = 0;
        RuntimeNavMesh.Status status = RuntimeNavMesh.Build(collision, () => now += 20, FieldManager.NavmeshBudgetMs, out DtNavMesh? mesh, out RuntimeNavMesh.Stats stats);
        Assert.That(status, Is.EqualTo(RuntimeNavMesh.Status.Built));
        Assert.That(mesh, Is.Not.Null);
        Assert.That(stats.Tiles, Is.LessThanOrEqualTo(18 * 18));
        Assert.That(stats.Links, Is.GreaterThan(0), "the stairs have step links");
        Assert.That(now, Is.LessThanOrEqualTo(FieldManager.NavmeshBudgetMs));

        // Past the budget the build stops between tiles and leaves no mesh.
        now = 0;
        status = RuntimeNavMesh.Build(collision, () => now += 20, 100, out mesh, out _);
        Assert.That(status, Is.EqualTo(RuntimeNavMesh.Status.OverBudget));
        Assert.That(mesh, Is.Null);
    }

    [Test]
    public void StepLinksCrossTileEdges() {
        // Steps one block up all along x: every tile edge they cross has links both ways.
        var cells = FloorCells().ToList();
        for (int x = -Half; x <= Half; x++) {
            for (int z = 0; z <= (x + Half) / 2 - 1; z++) {
                cells.AddRange(Enumerable.Range(-1, 3).Select(y => (x, y, z)));
            }
        }
        DtNavMesh mesh = Build(new FieldCollision(cells, [], []));
        var navigation = new Navigation(mesh, new FieldCollision(cells, [], []));
        long low = NearestRef(navigation, new Vector3(-Half * 150, 0, 0));
        long high = NearestRef(navigation, new Vector3(Half * 150, 0, Half / 1 * 150));
        Assert.That(navigation.WayBackPart(low, true), Is.EqualTo(navigation.WayBackPart(high, true)));
        Assert.That(navigation.WayBackPart(low, false), Is.Not.EqualTo(navigation.WayBackPart(high, false)));
    }

    [TestCase(0, 0, 0xff)]
    [TestCase(5, 0, 0)]
    [TestCase(5, 5, 1)]
    [TestCase(0, 5, 2)]
    [TestCase(-5, 5, 3)]
    [TestCase(-5, 0, 4)]
    [TestCase(-5, -5, 5)]
    [TestCase(0, -5, 6)]
    [TestCase(5, -5, 7)]
    public void LinkSideIsDetoursClassification(float x, float z, int side) {
        Assert.That(NavMeshStepLinks.Side(new RcVec3f(x, 0, z), new RcVec3f(-1, 0, -1), new RcVec3f(1, 0, 1)), Is.EqualTo(side));
    }

    // 4000 cubes: towers (3 x 3, 12 high), walls (4 high) and stairs (up to 6), inside the room's bounds.
    internal static List<(int X, int Y, int Z)> FullRoom() {
        var cells = new HashSet<(int X, int Y, int Z)>();
        void Add(int x, int y, int z) {
            if (cells.Count < DesignLabCubes.Cap && DesignLabCubes.InBounds(x, y, z) && !DesignLabCubes.IsStartFloor(x, y, z)) {
                cells.Add((x, y, z));
            }
        }
        for (int tx = DesignLabCubes.MinX + 2; tx <= DesignLabCubes.MaxX - 3; tx += 12) {
            for (int ty = DesignLabCubes.MinY + 2; ty <= DesignLabCubes.MaxY - 3; ty += 12) {
                for (int z = 0; z < 12; z++) {
                    for (int i = 0; i < 9; i++) {
                        Add(tx + i % 3, ty + i / 3, z);
                    }
                }
                for (int s = 0; s < 6; s++) {
                    for (int z = 0; z <= s; z++) {
                        Add(tx + 4 + s, ty, z);
                        Add(tx + 4 + s, ty + 1, z);
                    }
                }
            }
        }
        for (int y = DesignLabCubes.MinY; cells.Count < DesignLabCubes.Cap; y += 6) {
            for (int x = DesignLabCubes.MinX; x <= DesignLabCubes.MaxX; x++) {
                for (int z = 0; z < 4; z++) {
                    Add(x, y % (DesignLabCubes.MaxY - DesignLabCubes.MinY) + DesignLabCubes.MinY, z);
                }
            }
        }
        return cells.ToList();
    }

    private static long NearestRef(Navigation navigation, Vector3 point) {
        var query = new DtNavMeshQuery(navigation.NavMesh!);
        query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(point), AgentNavigation.NearestPolyExtents, Navigation.WalkFilter(),
            out long polyRef, out _, out _);
        Assert.That(polyRef, Is.Not.Zero, $"no poly near {point}");
        return polyRef;
    }

    private static List<long> GroundRefs(DtNavMesh mesh) {
        var refs = new List<long>();
        for (int t = 0; t < mesh.GetMaxTiles(); t++) {
            DtMeshTile? tile = mesh.GetTile(t);
            if (tile?.data?.header == null) {
                continue;
            }
            long baseRef = mesh.GetPolyRefBase(tile);
            for (int p = 0; p < tile.data.header.polyCount; p++) {
                if (tile.data.polys[p].GetPolyType() == DtPolyTypes.DT_POLYTYPE_GROUND) {
                    refs.Add(baseRef | (long) p);
                }
            }
        }
        return refs;
    }
}
