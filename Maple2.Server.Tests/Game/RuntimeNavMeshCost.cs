using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DotRecast.Detour;
using Maple2.Model.Game.Field;
using Maple2.Server.Game.Manager.Field;

namespace Maple2.Server.Tests.Game;

// What a design lab room's navmesh build costs on this machine (run by hand, prints only): on the lab map's own start
// floor and on a floor over the room's whole bounds, alone, with 1000 and with 4000 cubes; the memory a built mesh keeps; 50 rooms starting at once through
// the server's build slots.
[Explicit("measurement")]
[NonParallelizable]
public class RuntimeNavMeshCost {
    private static FieldCollision LabFloor() => new(
        from x in Enumerable.Range(DesignLabCubes.MinX, DesignLabCubes.MaxX - DesignLabCubes.MinX + 1)
        from y in Enumerable.Range(DesignLabCubes.MinY, DesignLabCubes.MaxY - DesignLabCubes.MinY + 1)
        select (x, y, -1), [], []);

    // The lab map's own floor: the 5 x 5 start floor under z 0.
    private static FieldCollision StartFloor() => new(
        from x in Enumerable.Range(-4, 5) from y in Enumerable.Range(-4, 5) select (x, y, -1), [], []);

    private static (long Ms, long Bytes, RuntimeNavMesh.Stats Stats) Measure(FieldCollision map, List<(int X, int Y, int Z)> cubes) {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        long before = GC.GetTotalMemory(true);
        var watch = Stopwatch.StartNew();
        FieldCollision merged = map.WithCells(cubes);
        RuntimeNavMesh.Status status = RuntimeNavMesh.Build(merged, () => 0, long.MaxValue, out DtNavMesh? mesh, out RuntimeNavMesh.Stats stats);
        long ms = watch.ElapsedMilliseconds;
        Assert.That(status, Is.EqualTo(RuntimeNavMesh.Status.Built));
        long bytes = GC.GetTotalMemory(true) - before;
        GC.KeepAlive(mesh);
        GC.KeepAlive(merged);
        return (ms, bytes, stats);
    }

    [Test]
    public void BuildCost() {
        FieldCollision floor = LabFloor();
        List<(int X, int Y, int Z)> full = RuntimeNavMeshTests.FullRoom();
        FieldCollision start = StartFloor();
        var rows = new (string Name, FieldCollision Map, List<(int X, int Y, int Z)> Cubes)[] {
            ("start floor, empty", start, []), ("start floor, 1000 cubes", start, full.Take(1000).ToList()),
            ("start floor, 4000 cubes", start, full),
            ("whole-room floor, empty", floor, []), ("whole-room floor, 1000 cubes", floor, full.Take(1000).ToList()),
            ("whole-room floor, 4000 cubes", floor, full),
        };
        Measure(floor, full); // warm-up (JIT)
        foreach ((string name, FieldCollision map, List<(int X, int Y, int Z)> cubes) in rows) {
            var times = new List<long>();
            (long Ms, long Bytes, RuntimeNavMesh.Stats Stats) last = default;
            for (int i = 0; i < 5; i++) {
                last = Measure(map, cubes);
                times.Add(last.Ms);
            }
            times.Sort();
            TestContext.Out.WriteLine($"COST {name}: median {times[2]} ms (min {times[0]}, max {times[^1]}), kept {last.Bytes / 1024} KiB, " +
                $"{last.Stats.Triangles} triangles, {last.Stats.BuiltTiles}/{last.Stats.Tiles} tiles, {last.Stats.Polys} polys, {last.Stats.Links} step links");
        }

        // 50 rooms of 4000 cubes starting at once, through as many slots as the server takes.
        foreach ((string name, FieldCollision map) in new[] { ("start floor", start), ("whole-room floor", floor) }) {
            var slots = new SemaphoreSlim(FieldManager.NavmeshBuildSlots);
            var watch = Stopwatch.StartNew();
            long[] done = new long[50];
            Task[] tasks = Enumerable.Range(0, 50).Select(i => Task.Run(async () => {
                await slots.WaitAsync();
                try {
                    RuntimeNavMesh.Build(map.WithCells(full), () => 0, long.MaxValue, out _, out _);
                } finally {
                    slots.Release();
                }
                done[i] = watch.ElapsedMilliseconds;
            })).ToArray();
            Task.WaitAll(tasks);
            Array.Sort(done);
            TestContext.Out.WriteLine($"COST 50 rooms x 4000 cubes on the {name}, {FieldManager.NavmeshBuildSlots} slots ({Environment.ProcessorCount} cpus): " +
                $"first ready {done[0]} ms, median {done[25]} ms, last {done[^1]} ms");
        }
    }
}
