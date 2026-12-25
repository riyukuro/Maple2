using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Flat;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The breakables of the bonus maps name a drop box of their own (individualDropBoxId in the xblock). Their number per
// box, from the data pack's xblocks through MapEntityMapper. Needs MS2_DATA_FOLDER with Resource/Exported.m2d.
[NonParallelizable]
public class BreakableDropBoxDataTests {
    [TestCase("80000006_bonus", 340000003, 16)]
    [TestCase("80000007_bonus", 340000001, 8)]
    [TestCase("80000021_bonus", 350000011, 2)]
    [TestCase("80000023_bonus", 350000012, 2)]
    public void TheBonusMapsBreakablesKeepTheirOwnBox(string xblock, int boxId, int count) {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a data pack with Resource/Exported.m2d");
        }
        var parser = ExportedXBlocks.Parser(Path.Combine(root!, "Resource/Exported.m2d"));
        List<IMapEntity>? entities = null;
        parser.ParseMap(xblock, parsed => entities = parsed.ToList());
        Assert.That(entities, Is.Not.Null, $"Exported.m2d has the xblock {xblock}");

        int[] boxes = new MapEntityMapper(parser).ParseMap(xblock, entities!).Select(entity => entity.Block switch {
            Breakable breakable => breakable.IndividualDropBoxId,
            BreakableActor breakable => breakable.IndividualDropBoxId,
            _ => 0,
        }).Where(id => id != 0).ToArray();

        Assert.That(boxes, Is.EqualTo(Enumerable.Repeat(boxId, count)));
    }
}
