using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using DotRecast.Core.Numerics;
using DotRecast.Detour;
using DotRecast.Detour.Io;
using Maple2.Server.Game.Manager.Field;
using Maple2.Tools.DotRecast;

namespace Maple2.Server.Tests.Game;

// GoalCutOff and OutOfWalkReach read the labelled way-back parts of the navmesh instead of a path query per call. The
// two give the same answer: for a fixed random set of poly pairs, "a path query ends short of the goal poly" and "the
// two polys lie on different parts" agree, under the walk filter and the step-jump filter, on a mesh with a cut-off
// part and a step-jump link, and on two real maps' meshes (read from MS2_NAVMESH_FOLDER, else the build output's
// Navmeshes; those two are skipped without).
public class NpcReachLabelTests {
    private const int Pairs = 3000;

    private record Poly(long Ref, RcVec3f Centre);

    private static List<Poly> GroundPolys(DtNavMesh mesh) {
        var polys = new List<Poly>();
        for (int t = 0; t < mesh.GetMaxTiles(); t++) {
            DtMeshTile tile = mesh.GetTile(t);
            if (tile?.data?.header == null) {
                continue;
            }
            long baseRef = mesh.GetPolyRefBase(tile);
            for (int p = 0; p < tile.data.header.polyCount; p++) {
                DtPoly poly = tile.data.polys[p];
                if (poly.GetPolyType() != DtPolyTypes.DT_POLYTYPE_GROUND) {
                    continue;
                }
                float x = 0, y = 0, z = 0;
                for (int v = 0; v < poly.vertCount; v++) {
                    x += tile.data.verts[poly.verts[v] * 3];
                    y += tile.data.verts[poly.verts[v] * 3 + 1];
                    z += tile.data.verts[poly.verts[v] * 3 + 2];
                }
                polys.Add(new Poly(baseRef | (long) p, new RcVec3f(x / poly.vertCount, y / poly.vertCount, z / poly.vertCount)));
            }
        }
        return polys;
    }

    // Compares the two answers over the pairs; returns how many pairs were cut off (a mesh with one part gives none).
    private static int Compare(Navigation navigation, bool steps, int seed) {
        DtNavMesh mesh = navigation.NavMesh!;
        List<Poly> polys = GroundPolys(mesh);
        Assert.That(polys, Is.Not.Empty);
        IDtQueryFilter filter = steps ? navigation.StepJumpFilter : Navigation.WalkFilter();
        var query = new DtNavMeshQuery(mesh);
        var random = new Random(seed);
        int cutOff = 0;
        var mismatches = new List<string>();
        for (int i = 0; i < Pairs; i++) {
            Poly a = polys[random.Next(polys.Count)];
            Poly b = polys[random.Next(polys.Count)];
            bool path = AgentNavigation.PathCutOff(query, filter, a.Ref, b.Ref, a.Centre, b.Centre);
            bool labels = a.Ref != b.Ref && navigation.WayBackPart(a.Ref, steps) != navigation.WayBackPart(b.Ref, steps);
            if (path != labels) {
                mismatches.Add($"{a.Ref}->{b.Ref} path {path} labels {labels}");
            }
            cutOff += path ? 1 : 0;
        }
        Assert.That(mismatches, Is.Empty, $"steps {steps}: first {mismatches.FirstOrDefault()}");
        return cutOff;
    }

    internal static Navigation LoadMap(string block) {
        string? folder = Environment.GetEnvironmentVariable("MS2_NAVMESH_FOLDER");
        string file = Path.Combine(string.IsNullOrEmpty(folder) ? Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Navmeshes") : folder,
            block + ".navmesh");
        if (!System.IO.File.Exists(file)) {
            Assert.Ignore($"no {block}.navmesh (MS2_NAVMESH_FOLDER)");
        }
        DtNavMesh raw;
        using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read))
        using (var reader = new BinaryReader(stream)) {
            raw = new DtMeshSetReader().Read(reader, DotRecastHelper.VERTS_PER_POLY);
        }
        return new Navigation(raw);
    }

    [Test]
    public void TestMeshWithACutOffPart_LabelsAgreeWithThePathQuery() {
        using Navigation navigation = NpcCastGapTests.TwoIslands();
        Assert.That(Compare(navigation, steps: false, seed: 723), Is.GreaterThan(0), "the two islands are cut off from each other");
    }

    // Two islands joined by a step-jump link only: a walker has no way across (two parts), a monster that takes step
    // jumps has (one part), and the labels agree with the path query under both filters. Always runs, with no map data.
    [Test]
    public void TestMeshWithAStepLink_WalkPartsDiffer_StepPartsAreEqual() {
        using Navigation navigation = NpcCastGapTests.TwoIslands(stepLink: true);
        List<Poly> polys = GroundPolys(navigation.NavMesh!);
        Assert.That(polys, Has.Count.EqualTo(2));
        var query = new DtNavMeshQuery(navigation.NavMesh!);
        Poly near = polys[0], far = polys[1];

        Assert.Multiple(() => {
            Assert.That(navigation.WayBackPart(near.Ref, steps: false), Is.Not.EqualTo(navigation.WayBackPart(far.Ref, steps: false)), "walk parts");
            Assert.That(navigation.WayBackPart(near.Ref, steps: true), Is.EqualTo(navigation.WayBackPart(far.Ref, steps: true)), "step-jump parts");
            Assert.That(AgentNavigation.PathCutOff(query, Navigation.WalkFilter(), near.Ref, far.Ref, near.Centre, far.Centre), Is.True, "walk path");
            Assert.That(AgentNavigation.PathCutOff(query, navigation.StepJumpFilter, near.Ref, far.Ref, near.Centre, far.Centre), Is.False, "step-jump path");
            Assert.That(Compare(navigation, steps: false, seed: 723), Is.GreaterThan(0), "cut off for a walker");
            Assert.That(Compare(navigation, steps: true, seed: 724), Is.EqualTo(0), "not cut off for a step jumper");
        });
    }

    [TestCase("02020068_bf")]
    [TestCase("02000023_tw_ellinia")]
    public void RealMap_LabelsAgreeWithThePathQuery(string block) {
        using Navigation navigation = LoadMap(block);
        int walkCut = Compare(navigation, steps: false, seed: 723);
        int stepCut = Compare(navigation, steps: true, seed: 724);
        TestContext.Out.WriteLine($"{block}: {Pairs} pairs, cut off {walkCut} on the walk filter, {stepCut} on the step-jump filter");
    }

    // Cost per call on 02020068_bf: a path query across one part and across two, against the label lookups (the labels
    // are drawn once before timing). Prints; asserts only that the lookups are the cheaper.
    [Test]
    public void Cost_PerCall_PathQueryAgainstLabels() {
        using Navigation navigation = LoadMap("02020068_bf");
        DtNavMesh mesh = navigation.NavMesh!;
        List<Poly> polys = GroundPolys(mesh);
        IDtQueryFilter filter = Navigation.WalkFilter();
        var query = new DtNavMeshQuery(mesh);
        var random = new Random(723);
        var pairs = Enumerable.Range(0, 2000).Select(_ => (A: polys[random.Next(polys.Count)], B: polys[random.Next(polys.Count)])).ToList();
        foreach ((Poly a, Poly b) in pairs) {
            navigation.WayBackPart(a.Ref, false);
            navigation.WayBackPart(b.Ref, false);
        }
        var buffer = new List<long>();
        double Time(Func<Poly, Poly, bool> call) {
            foreach ((Poly a, Poly b) in pairs.Take(200)) {
                call(a, b);
            }
            var watch = Stopwatch.StartNew();
            const int rounds = 5;
            for (int r = 0; r < rounds; r++) {
                foreach ((Poly a, Poly b) in pairs) {
                    call(a, b);
                }
            }
            return watch.Elapsed.TotalMilliseconds * 1000 / (rounds * pairs.Count);
        }
        double path = Time((a, b) => AgentNavigation.PathCutOff(query, filter, a.Ref, b.Ref, a.Centre, b.Centre, buffer));
        double labels = Time((a, b) => a.Ref != b.Ref && navigation.WayBackPart(a.Ref, false) != navigation.WayBackPart(b.Ref, false));
        TestContext.Out.WriteLine($"cost per call: path query {path:F3} us, labels {labels:F3} us");
        Assert.That(labels, Is.LessThan(path));
    }
}
