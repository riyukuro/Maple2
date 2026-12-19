using System;
using System.IO;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools.DotRecast;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Van Corta (02000312_bf): the elevator shaft's barrier (trigger mesh 3001, 300 x 300 x 1800, top 3750) is baked into the
// navmesh, and its top was a 1-poly island 450 below the top floor (4200) that a snap could put the boss on. The bake
// disables it (NavMeshWallTops); the top floor, the shaft covers merged into it included, stays walkable. Reads the
// navmesh from MS2_NAVMESH_FOLDER (else the build output's Navmeshes); skipped without it.
public class VanCortaShaftNavmeshDataTests {
    private const string XBlock = "02000312_bf";
    private DtNavMesh? mesh;

    [SetUp]
    public void LoadMesh() {
        string? folder = Environment.GetEnvironmentVariable("MS2_NAVMESH_FOLDER");
        string file = Path.Combine(string.IsNullOrEmpty(folder) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Navmeshes") : folder,
            XBlock + ".navmesh");
        if (!System.IO.File.Exists(file)) {
            Assert.Ignore($"no {XBlock}.navmesh (MS2_NAVMESH_FOLDER)");
        }
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read);
        using var reader = new BinaryReader(stream);
        mesh = new DtMeshSetReader().Read(reader, DotRecastHelper.VERTS_PER_POLY);
    }

    // FieldManager.FindNearestPoly: the walk filter (filter 0) and the agent extents; null = no poly.
    private Vector3? Snap(Vector3 point) {
        var query = new DtNavMeshQuery(mesh!);
        DtStatus status = query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(point), AgentNavigation.NearestPolyExtents,
            Navigation.WalkFilter(), out long polyRef, out RcVec3f nearest, out _);
        return status.Succeeded() && polyRef != 0 ? DotRecastHelper.FromNavMeshSpace(nearest) : null;
    }

    [Test]
    public void BarrierTop_TakesNoSnap() {
        foreach (Vector3 point in new[] { new Vector3(-75, -75, 3770), new Vector3(-75, -75, 3900), new Vector3(0, 0, 3760) }) {
            Vector3? snapped = Snap(point);
            Assert.That(snapped == null || MathF.Abs(snapped.Value.Z - 3750) > 50, Is.True, $"{point} snaps to the barrier top at {snapped}");
        }
    }

    [Test]
    public void TopFloorAndShaftCovers_StayWalkable() {
        foreach (Vector3 point in new[] { new Vector3(450, 450, 4210), new Vector3(300, 300, 4210), new Vector3(-75, -75, 4210) }) {
            Vector3? snapped = Snap(point);
            Assert.That(snapped, Is.Not.Null, $"{point} is off the navmesh");
            Assert.That(snapped!.Value.Z, Is.EqualTo(4200).Within(20), $"{point}");
        }
    }
}
