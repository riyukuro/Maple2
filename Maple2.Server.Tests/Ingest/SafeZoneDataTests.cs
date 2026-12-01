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

// The MS2SafeZone markers of every xblock of the data pack, as the mapper reads them: each one has a finite position,
// and lies inside the bounding box of its map where the map has one. Needs MS2_DATA_FOLDER with
// Resource/Exported.m2d; without it the test is ignored.
[NonParallelizable]
public class SafeZoneDataTests {
    [Test]
    public void EverySafeZone_IsReadAndStandsInsideItsMap() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder with Resource/Exported.m2d");
        }

        using var exported = new M2dReader(Path.Combine(root, "Resource/Exported.m2d"));
        var parser = new XBlockParser(exported, new FlatTypeIndex(exported));
        var zonesByMap = new SortedDictionary<string, List<Ms2SafeZone>>();
        var outside = new List<string>();
        int hidden = 0;
        foreach ((string xblock, var entities) in parser.Parallel().ToList()) {
            var zones = entities.OfType<IMS2SafeZone>().Select(MapEntityMapper.SafeZoneOf).ToList();
            if (zones.Count == 0) {
                continue;
            }
            zonesByMap[xblock] = zones;
            // The map's box is its first two bounding markers (as the mapper reads them).
            List<Vector3> corners = entities.OfType<IMS2Bounding>().Take(2).Select(marker => marker.Position).ToList();
            foreach (Ms2SafeZone zone in zones) {
                if (!float.IsFinite(zone.Position.X) || !float.IsFinite(zone.Position.Y) || !float.IsFinite(zone.Position.Z)) {
                    outside.Add($"{xblock}: {zone.Position} is not a point");
                    continue;
                }
                if (!zone.Visible) {
                    hidden++;
                }
                if (corners.Count == 2 && !Inside(corners[0], corners[1], zone.Position)) {
                    outside.Add($"{xblock}: {zone.Position} outside {corners[0]} / {corners[1]}");
                }
            }
        }

        TestContext.Out.WriteLine($"{zonesByMap.Count} xblocks with safe zones, {zonesByMap.Values.Sum(list => list.Count)} markers, {hidden} not visible");
        Assert.That(zonesByMap, Is.Not.Empty);
        Assert.That(outside, Is.Empty, string.Join("\n", outside.Take(20)));

        // The recon's two example maps, when the pack has them.
        if (zonesByMap.TryGetValue("02000207_bf", out List<Ms2SafeZone>? zakum)) {
            Assert.That(zakum.Select(zone => zone.Position), Is.EqualTo(new[] { new Vector3(-1800, -1650, 3450) }));
        }
        if (zonesByMap.TryGetValue("02000311_bf", out List<Ms2SafeZone>? pyratalos)) {
            Assert.That(pyratalos.Select(zone => zone.Position), Is.EquivalentTo(new[] { new Vector3(300, -600, 4350), new Vector3(300, -2250, 4350) }));
        }
    }

    private static bool Inside(Vector3 a, Vector3 b, Vector3 point) {
        const float slack = 150f;
        return point.X >= MathF.Min(a.X, b.X) - slack && point.X <= MathF.Max(a.X, b.X) + slack &&
               point.Y >= MathF.Min(a.Y, b.Y) - slack && point.Y <= MathF.Max(a.Y, b.Y) + slack &&
               point.Z >= MathF.Min(a.Z, b.Z) - slack && point.Z <= MathF.Max(a.Z, b.Z) + slack;
    }
}
