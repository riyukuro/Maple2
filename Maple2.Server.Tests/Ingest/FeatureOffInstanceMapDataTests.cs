using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Flat;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.Flat.physxmodellibrary;
using Maple2.File.Flat.standardmodellibrary;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Ingest;

// The design lab map (62900000) from the data pack, as the ingest builds it: the map row (MapMapper reads its map
// file past the feature filter), its xblock in the set the entity and navmesh mappers take (both map the xblocks of
// the map rows), the xblock's entities through MapEntityMapper and the cubes the navmesh is built from. Needs
// MS2_DATA_FOLDER with Xml.m2d and Resource/Exported.m2d, LOCALE and MS2_FEATURE_ENV as the ingest takes them; the
// test calls Assert.Ignore without the data pack.
[NonParallelizable]
public class FeatureOffInstanceMapDataTests {
    [Test]
    public void LabMap_IsBuiltWithItsEntitiesAndNavMeshInput() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Resource/Exported.m2d");
        }
        (_, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();

        Assert.That(maps.TryGetValue(DesignLabRules.MapId, out MapMetadata? lab), Is.True, "map 62900000 is ingested");
        Assert.That(lab!.XBlock, Is.Not.Empty);
        HashSet<string> xBlocks = maps.Values.Select(map => map.XBlock).ToHashSet();
        Assert.That(xBlocks, Does.Contain(lab.XBlock), "the entity and navmesh mappers take its xblock");

        using var exported = new M2dReader(Path.Combine(root!, "Resource/Exported.m2d"));
        var parser = new XBlockParser(exported, new FlatTypeIndex(exported));
        List<IMapEntity>? entities = null;
        foreach ((string xblock, IEnumerable<IMapEntity> parsed) in parser.Parallel()) {
            if (string.Equals(xblock, lab.XBlock, StringComparison.OrdinalIgnoreCase)) {
                entities = parsed.ToList();
            }
        }
        Assert.That(entities, Is.Not.Null, $"Exported.m2d has the xblock {lab.XBlock}");

        List<MapEntity> mapped = new MapEntityMapper(parser).ParseMap(lab.XBlock, entities!).ToList();
        // The navmesh's own input: placed cubes that make the walkable mesh (NavMeshMapper.GenerateNavMesh).
        int navCubes = entities!.Count(entity => entity is IMS2PathEngineTOK { doesMakeTOK: true } and IPlaceable
            and (IPhysXWhitebox or IMS2MapProperties));
        TestContext.Out.WriteLine($"{lab.XBlock}: {entities!.Count} entities, {mapped.Count} mapped, {navCubes} navmesh cubes");
        Assert.Multiple(() => {
            Assert.That(mapped, Is.Not.Empty, "MapEntityMapper maps entities of the lab");
            Assert.That(navCubes, Is.GreaterThan(0), "the lab has cubes for its navmesh");
        });
    }
}
