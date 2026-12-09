using System;
using System.IO;
using System.Numerics;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Tools.DotRecast;
using NUnit.Framework;

namespace Maple2.Server.Tests.Game;

// Why the home OX quiz entrants come in on the stage by portal and are not moved there by the server: the stadium's
// navmesh (61000011_me) has no polygon on the stage top (the stage is built of toggled meshes the bake leaves out), so a
// server move onto it (FieldPlayer.MoveToPortal asks the navmesh first) is refused. The spectator spot has one. Reads the
// map's navmesh from MS2_NAVMESH_FOLDER (else the build output's Navmeshes); skipped without it.
public class UgcOxStageNavmeshDataTests {
    private const string XBlock = "61000011_me";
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

    // The field's ValidPosition query: the nearest polygon within the agents' search extents, none = not valid.
    private bool OnNavmesh(Vector3 point) {
        var query = new DtNavMeshQuery(mesh!);
        DtStatus status = query.FindNearestPoly(DotRecastHelper.ToNavMeshSpace(point), AgentNavigation.NearestPolyExtents,
            new DtQueryDefaultFilter(), out long polyRef, out _, out _);
        return status.Succeeded() && polyRef != 0;
    }

    [Test]
    public void StageTop_IsNotOnTheNavmesh() {
        // Portal 1 (the stage centre, 300 spread) and spots across the stage box 105 (x -1500..900, y -450..750, z 900..1500).
        foreach (Vector3 point in new[] {
                     new Vector3(-300, 150, 1050), new Vector3(-300, 150, 1150), new Vector3(0, 150, 1050),
                     new Vector3(-300, -150, 1050), new Vector3(-300, 450, 1050), new Vector3(-600, 150, 1050),
                 }) {
            Assert.That(OnNavmesh(point), Is.False, $"the stage top at {point} is on the navmesh");
        }
    }

    [Test]
    public void SpectatorSpot_IsOnTheNavmesh() {
        Assert.That(OnNavmesh(new Vector3(-300, -1050, 1050)), Is.True);
    }
}
