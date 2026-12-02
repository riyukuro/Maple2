using System;
using System.Collections.Generic;
using System.Linq;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The region markers (MS2RegionSpawn, the points the map's spawn rows put their mobs around) of every xblock of the
// data pack and the reach the mapper gives them: the half of the marker's box, 0 for a box set to 0,0,0, 250 for a
// marker of a kind without a box. Needs MS2_DATA_FOLDER with Resource/Exported.m2d; without it the test is ignored.
[NonParallelizable]
public class RegionSpawnDimensionDataTests {
    [Test]
    public void EveryRegionMarker_ReachesNoFurtherThanItsBox() {
        IReadOnlyDictionary<string, MapXBlockCensus.Map>? maps = MapXBlockCensus.Maps();
        if (maps == null) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Resource/Exported.m2d");
        }

        int markers = 0;
        int boxed = 0;
        int unboxed = 0;
        var zeroBoxes = new List<string>();
        int radiusMarkers = 0;
        var byReach = new SortedDictionary<int, int>();
        var tooFar = new List<string>();
        foreach ((string xblock, MapXBlockCensus.Map map) in maps!) {
            foreach (Ms2RegionSpawn region in map.Regions) {
                markers++;
                byReach[region.SpawnDistance] = byReach.GetValueOrDefault(region.SpawnDistance) + 1;
                if (region.SpawnRadius >= 1) {
                    radiusMarkers++;
                    if (region.SpawnDistance != (int) region.SpawnRadius) {
                        tooFar.Add($"{xblock}/{region.Id}: radius {region.SpawnRadius} reach {region.SpawnDistance}");
                    }
                } else if (region.HasDimension && region.RegionDimension.X >= 2 && region.RegionDimension.Y >= 2) {
                    boxed++;
                    if (region.SpawnDistance * 2 > MathF.Min(region.RegionDimension.X, region.RegionDimension.Y)) {
                        tooFar.Add($"{xblock}/{region.Id}: {region.RegionDimension} reach {region.SpawnDistance}");
                    }
                } else if (region.HasDimension) {
                    // A box the map sets to nothing: the mobs stand on the point.
                    zeroBoxes.Add($"{xblock}/{region.Id}{(region.UseRotAsSpawnDir ? " (faces its rotation)" : "")}");
                    if (region.SpawnDistance != 0) {
                        tooFar.Add($"{xblock}/{region.Id}: box {region.RegionDimension}, reach {region.SpawnDistance}");
                    }
                } else {
                    unboxed++;
                    if (region.SpawnDistance != Ms2RegionSpawn.DefaultSpawnDistance) {
                        tooFar.Add($"{xblock}/{region.Id}: no box, reach {region.SpawnDistance}");
                    }
                }
            }
        }

        TestContext.Out.WriteLine($"{markers} region markers: {boxed} with a box, {zeroBoxes.Count} with an empty box, {unboxed} without; reach counts " +
                                  string.Join(", ", byReach.Select(pair => $"{pair.Key}:{pair.Value}")));
        TestContext.Out.WriteLine($"markers with a SpawnRadius: {radiusMarkers}");
        TestContext.Out.WriteLine("empty boxes (spawn on the point): " + string.Join(", ", zeroBoxes.OrderBy(name => name)));
        Assert.That(markers, Is.GreaterThan(0));
        Assert.That(boxed, Is.GreaterThan(unboxed), "the markers carry their boxes");
        Assert.That(tooFar, Is.Empty, string.Join("\n", tooFar.Take(20)));
    }
}
