using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The region markers (MS2RegionSpawn, the points the map's spawn rows put their mobs around) of every xblock of the
// data pack and the reach the mapper gives them: the half of the marker's box, a marker without one keeps 250.
// Needs MS2_DATA_FOLDER with Resource/Exported.m2d; without it the test is ignored.
[NonParallelizable]
public class RegionSpawnDimensionDataTests {
    [Test]
    public void EveryRegionMarker_ReachesNoFurtherThanItsBox() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Resource/Exported.m2d");
        }

        using var exported = new M2dReader(Path.Combine(root, "Resource/Exported.m2d"));
        var parser = new XBlockParser(exported, new FlatTypeIndex(exported));
        int markers = 0;
        int boxed = 0;
        int unboxed = 0;
        var zeroBoxes = new List<string>();
        int radiusMarkers = 0;
        var byReach = new SortedDictionary<int, int>();
        var tooFar = new List<string>();
        var radii = new SortedDictionary<float, int>();  // SpawnRadius above 0, by radius
        foreach ((string xblock, var entities) in parser.Parallel()) {
            foreach (IMS2RegionSpawnBase spawn in entities.OfType<IMS2RegionSpawnBase>()) {
                markers++;
                if (spawn is IMS2RegionSpawn { SpawnRadius: > 0 } radius) {
                    radii[radius.SpawnRadius] = radii.GetValueOrDefault(radius.SpawnRadius) + 1;
                }
                Vector3 dimension = MapEntityMapper.RegionDimensionOf(spawn);
                bool hasBox = spawn is IMS2RegionBoxSpawn;
                var region = new Ms2RegionSpawn(spawn.SpawnPointID, spawn.UseRotAsSpawnDir, spawn.Position, spawn.Rotation, dimension, MapEntityMapper.RegionRadiusOf(spawn), hasBox);
                byReach[region.SpawnDistance] = byReach.GetValueOrDefault(region.SpawnDistance) + 1;
                if (MapEntityMapper.RegionRadiusOf(spawn) >= 1) {
                    radiusMarkers++;
                    if (region.SpawnDistance != (int) MapEntityMapper.RegionRadiusOf(spawn)) {
                        tooFar.Add($"{xblock}/{spawn.SpawnPointID}: radius {MapEntityMapper.RegionRadiusOf(spawn)} reach {region.SpawnDistance}");
                    }
                } else if (hasBox && dimension.X >= 2 && dimension.Y >= 2) {
                    boxed++;
                    if (region.SpawnDistance * 2 > MathF.Min(dimension.X, dimension.Y)) {
                        tooFar.Add($"{xblock}/{spawn.SpawnPointID}: {dimension} reach {region.SpawnDistance}");
                    }
                } else if (hasBox) {
                    // A box the map sets to nothing: the mobs stand on the point.
                    zeroBoxes.Add($"{xblock}/{spawn.SpawnPointID}{(spawn.UseRotAsSpawnDir ? " (faces its rotation)" : "")}");
                    if (region.SpawnDistance != 0) {
                        tooFar.Add($"{xblock}/{spawn.SpawnPointID}: box {dimension}, reach {region.SpawnDistance}");
                    }
                } else {
                    unboxed++;
                    if (region.SpawnDistance != Ms2RegionSpawn.DefaultSpawnDistance) {
                        tooFar.Add($"{xblock}/{spawn.SpawnPointID}: no box, reach {region.SpawnDistance}");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"{markers} region markers: {boxed} with a box, {zeroBoxes.Count} with an empty box, {unboxed} without; reach counts " +
                                  string.Join(", ", byReach.Select(pair => $"{pair.Key}:{pair.Value}")));
        TestContext.Out.WriteLine($"markers with a SpawnRadius: {radiusMarkers}");
        TestContext.Out.WriteLine("empty boxes (spawn on the point): " + string.Join(", ", zeroBoxes.OrderBy(name => name)));
        Assert.That(radiusMarkers, Is.EqualTo(radii.Values.Sum()));
        Assert.That(markers, Is.GreaterThan(0));
        Assert.That(boxed, Is.GreaterThan(unboxed), "the markers carry their boxes");
        Assert.That(tooFar, Is.Empty, string.Join("\n", tooFar.Take(20)));
    }
}
