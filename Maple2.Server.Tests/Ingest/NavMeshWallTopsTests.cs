using System;
using System.Collections.Generic;
using System.Linq;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Recast.Toolset.Builder;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools.DotRecast;
using NUnit.Framework;

namespace Maple2.Server.Tests.Ingest;

// The navmesh bake disables the top of a wall-type trigger mesh (NavMeshWallTops): a tall barrier's top is an island no
// one walks onto, but a position snap near it put an npc there (the Van Corta boss in the elevator shaft). Floor-type
// trigger meshes (bridges, covers, steps, tiles over a pit) keep their tops. Meshes here are in navmesh space (map
// units / 100, y up): a floor at height 0 and a 1 x 1 x 18 mesh box at the origin unless a test says otherwise.
public class NavMeshWallTopsTests {
    private readonly record struct Rect(float X0, float Z0, float X1, float Z1, float Y);

    private static readonly Rect Floor = new(-10, -10, 10, -1, 0);
    private static readonly Rect Top = new(-0.7f, -0.7f, 0.7f, 0.7f, 18);
    private static readonly (RcVec3f, RcVec3f) Wall = (new RcVec3f(-1, 0, -1), new RcVec3f(1, 18, 1));

    // One tile of axis-aligned quads; links joins quad a's +x edge to quad b's -x edge.
    private static DtMeshData Mesh(Rect[] rects, (int A, int B)[]? links = null) {
        const float cell = 0.05f;
        var bmin = new RcVec3f(-20, -1, -20);
        var verts = new List<int>();
        var polys = new List<int>();
        for (int i = 0; i < rects.Length; i++) {
            Rect r = rects[i];
            int y = (int) MathF.Round((r.Y - bmin.Y) / cell);
            int x0 = (int) MathF.Round((r.X0 - bmin.X) / cell), x1 = (int) MathF.Round((r.X1 - bmin.X) / cell);
            int z0 = (int) MathF.Round((r.Z0 - bmin.Z) / cell), z1 = (int) MathF.Round((r.Z1 - bmin.Z) / cell);
            int first = verts.Count / 3;
            verts.AddRange([x0, y, z0, x0, y, z1, x1, y, z1, x1, y, z0]);
            int[] neighbours = [0xffff, 0xffff, 0xffff, 0xffff, 0xffff, 0xffff];
            foreach ((int a, int b) in links ?? []) {
                if (a == i) neighbours[2] = b; // edge 2 = the +x side
                if (b == i) neighbours[0] = a; // edge 0 = the -x side
            }
            polys.AddRange([first, first + 1, first + 2, first + 3, 0xffff, 0xffff]);
            polys.AddRange(neighbours);
        }
        var option = new DtNavMeshCreateParams {
            verts = verts.ToArray(),
            vertCount = verts.Count / 3,
            polys = polys.ToArray(),
            polyAreas = new int[rects.Length],
            polyFlags = Enumerable.Repeat(SampleAreaModifications.SAMPLE_POLYFLAGS_WALK, rects.Length).ToArray(),
            polyCount = rects.Length,
            nvp = 6,
            walkableHeight = 2,
            walkableRadius = 0.3f,
            walkableClimb = 0.7f,
            bmin = bmin,
            bmax = new RcVec3f(20, 30, 20),
            cs = cell,
            ch = cell,
            buildBvTree = true,
        };
        return DtNavMeshBuilder.CreateNavMeshData(option)!;
    }

    private static bool Disabled(DtMeshData data, int poly) => data.polys[poly].flags == SampleAreaModifications.SAMPLE_POLYFLAGS_DISABLED;

    // The poly the field's walk filter snaps the point to (FieldManager.FindNearestPoly: filter 0, the agent extents).
    private static long Snap(DtMeshData data, RcVec3f point) {
        var navMesh = new DtNavMesh();
        Assert.That(navMesh.Init(data, 6, 0).Succeeded(), Is.True);
        var query = new DtNavMeshQuery(navMesh);
        query.FindNearestPoly(point, AgentNavigation.NearestPolyExtents, Navigation.WalkFilter(), out long polyRef, out _, out _);
        return polyRef;
    }

    [Test]
    public void WallTop_IsDisabled_AndTakesNoSnap() {
        DtMeshData before = Mesh([Floor, Top]);
        Assert.That(Snap(before, new RcVec3f(0, 18.2f, 0)), Is.Not.Zero, "without the bake step a snap above the wall lands on its top");

        DtMeshData data = Mesh([Floor, Top]);
        Assert.That(NavMeshWallTops.Disable(data, [Wall]), Is.EqualTo(1));
        Assert.That(Disabled(data, 1), Is.True);
        Assert.That(Disabled(data, 0), Is.False, "the floor stays walkable");
        Assert.That(Snap(data, new RcVec3f(0, 18.2f, 0)), Is.Zero);
        Assert.That(Snap(data, new RcVec3f(0, 0.2f, -5)), Is.Not.Zero);
    }

    [Test]
    public void TopThatContinuesPastTheMesh_StaysWalkable() {
        // a bridge: the top is linked to walkable ground beyond the mesh
        DtMeshData data = Mesh([Floor, Top, new Rect(0.7f, -0.7f, 6, 0.7f, 18)], [(1, 2)]);
        Assert.That(NavMeshWallTops.Disable(data, [Wall]), Is.Zero);
    }

    [Test]
    public void TopWithinOneStepOfOtherGround_StaysWalkable() {
        // a ledge 1.5 below the top beside the mesh: a step link reaches the top
        DtMeshData data = Mesh([Floor, Top, new Rect(1.2f, -3, 4, 3, 16.5f)]);
        Assert.That(NavMeshWallTops.Disable(data, [Wall]), Is.Zero);
    }

    [Test]
    public void StepHighBlock_StaysWalkable() {
        DtMeshData data = Mesh([Floor, Top with { Y = 1.5f }]);
        Assert.That(NavMeshWallTops.Disable(data, [(new RcVec3f(-1, 0, -1), new RcVec3f(1, 1.5f, 1))]), Is.Zero);
    }

    [Test]
    public void FloatingTile_StaysWalkable() {
        // a tile over a pit: its bottom (15) is above the floor beside it
        DtMeshData data = Mesh([Floor, Top]);
        Assert.That(NavMeshWallTops.Disable(data, [(new RcVec3f(-1, 15, -1), new RcVec3f(1, 18, 1))]), Is.Zero);
    }

    [Test]
    public void TopWithNoFloorBeside_StaysWalkable() {
        DtMeshData data = Mesh([Top]);
        Assert.That(NavMeshWallTops.Disable(data, [Wall]), Is.Zero);
    }

    [Test]
    public void RowOfWalls_SharedTopIsDisabled() {
        // two meshes side by side: the bake merges their tops into one poly over both (its centre lies in the second)
        DtMeshData data = Mesh([Floor, new Rect(-0.7f, -0.7f, 4.7f, 0.7f, 18)]);
        Assert.That(NavMeshWallTops.Disable(data, [Wall, (new RcVec3f(1, 0, -1), new RcVec3f(5, 18, 1))]), Is.EqualTo(1));
        Assert.That(Disabled(data, 1), Is.True);
    }
}
