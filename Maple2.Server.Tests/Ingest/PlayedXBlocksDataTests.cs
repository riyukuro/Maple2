using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.Helpers;
using Maple2.File.Ingest.Mapper;
using Maple2.File.IO;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Ingest;

// The map xblocks of the played client's Exported pack (MS2_PLAYED_CLIENT_EXPORTED) against the data folder's, as the
// ingest reads them (PlayedXBlocks). The client loads a field's entities from its own pack; before, the server placed
// the data folder's (02000132_bf: a liftable phone box the played client does not have, and no boss gate portal). Needs the data env of
// MapPropertyDataTests with Resource/Exported.m2d, and MS2_PLAYED_CLIENT_EXPORTED; Assert.Ignore without them.
[NonParallelizable]
public class PlayedXBlocksDataTests {
    private static (string Pack, string Played) Paths() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        string? played = PlayedXBlocks.Path(Environment.GetEnvironmentVariable(PlayedXBlocks.Option));
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d")) || played == null || !System.IO.File.Exists(played)) {
            Assert.Ignore($"MS2_DATA_FOLDER with Resource/Exported.m2d and {PlayedXBlocks.Option} are not set");
        }
        return (Path.Combine(root!, "Resource/Exported.m2d"), played!);
    }

    // The ingest reads the played pack's entities: in 02000132_bf the played client lacks one of the three liftable phone boxes (an object
    // weapon a player can pick up) and has a portal Portal_BossGate1 the data pack lacks.
    [Test]
    public void PlayedPack_GivesTheMapEntities() {
        (string pack, string played) = Paths();
        string exported = PlayedXBlocks.ExportedPath(pack, played);
        Assert.That(exported, Is.EqualTo(played));
        Assert.That(PlayedXBlocks.ExportedPath(pack, null), Is.EqualTo(pack), "without the option the data folder's pack");

        const string xblock = "02000132_bf";
        // Of the three phone boxes there, the played client lacks this one.
        const string PhoneBox = "ke_liftup_phonebox_A01_L[10, 15, 37]";
        List<string> Names(string path) {
            XBlockParser parser = ExportedXBlocks.Parser(path);
            return PlayedXBlocks.Entities(parser, new MapEntityMapper(parser), xblock).Values
                .Where(entity => entity.Block is ObjectWeapon or Portal).Select(entity => entity.Name).Order().ToList();
        }
        List<string> before = Names(pack);
        List<string> after = Names(exported);
        XBlockParser readParser = ExportedXBlocks.Parser(exported);
        foreach (MapEntity gate in PlayedXBlocks.Entities(readParser, new MapEntityMapper(readParser), xblock).Values.Where(entity => entity.Name == "Portal_BossGate1")) {
            TestContext.Out.WriteLine($"{xblock} {gate.Name}: {gate.Block}");
        }
        TestContext.Out.WriteLine($"{xblock} object weapons and portals: data pack {string.Join(", ", before)}; read {string.Join(", ", after)}");
        Assert.Multiple(() => {
            Assert.That(before, Does.Contain(PhoneBox), "the data pack has the phone box");
            Assert.That(after, Does.Not.Contain(PhoneBox), "the played client has not");
            Assert.That(before, Does.Not.Contain("Portal_BossGate1"));
            Assert.That(after, Does.Contain("Portal_BossGate1"), "the played client's boss gate portal");
        });
    }

    // Per entity kind, the map entities the played pack changes; every spawn point id of the data pack (npc, pc, event
    // and region spawns the map spawn tags and the server's combine spawn tables name) is still there.
    [Test]
    public void PlayedPack_KeepsEverySpawnPointId() {
        (string pack, string played) = Paths();
        (_, Dictionary<int, MapMetadata> maps) = MapPropertyDataTests.Load();
        using var packReader = new M2dReader(pack);
        using var playedReader = new M2dReader(played);
        PlayedXBlocks.Census census = PlayedXBlocks.Diff(packReader, ExportedXBlocks.Parser(pack), playedReader, ExportedXBlocks.Parser(played),
            maps.Values.Select(map => map.XBlock));
        TestContext.Out.WriteLine($"same {census.Same}, other entities {census.Differ}, other bytes {census.DifferUnmapped}, played only {census.PlayedOnly}, pack only {census.PackOnly}");
        foreach ((string kind, PlayedXBlocks.KindCount count) in census.Kinds) {
            TestContext.Out.WriteLine($"  {kind}: +{count.Added} -{count.Removed} ~{count.Changed}");
        }
        foreach (string example in census.Examples) {
            TestContext.Out.WriteLine($"  {example}");
        }
        Assert.Multiple(() => {
            Assert.That(census.Same, Is.GreaterThan(1000), "most map xblocks are the same");
            Assert.That(census.PackOnly, Is.Zero, "every map xblock of the data pack is in the played pack");
            Assert.That(census.Kinds.GetValueOrDefault(nameof(ObjectWeapon))?.Removed ?? 0, Is.GreaterThanOrEqualTo(1), "02000132_bf phone box");
            Assert.That(census.Kinds.GetValueOrDefault(nameof(Portal))?.Added ?? 0, Is.GreaterThanOrEqualTo(1), "02000132_bf Portal_BossGate1");
            Assert.That(census.LostSpawnIds, Is.Empty, "spawn point ids the played pack lacks");
        });
    }

    // Every block type whose id other data names: region spawns and spawn points (spawn tags, combine spawn), interact
    // objects and breakables (triggers); other blocks and id 0 carry none.
    private static IEnumerable<TestCaseData> IdBearingBlocks() {
        yield return new TestCaseData(new Ms2RegionSpawn(7, false, default, default), new[] { 7 }).SetName("RegionSpawn");
        yield return new TestCaseData(new SpawnPointNPC("npc", 11, default, default, true, true, 0, [], 0, null), new[] { 11 }).SetName("SpawnPointNPC");
        yield return new TestCaseData(new SpawnPointPC(12, default, default, true, true), new[] { 12 }).SetName("SpawnPointPC");
        yield return new TestCaseData(new Ms2InteractActor(13, default, default), new[] { 13 }).SetName("InteractActor");
        yield return new TestCaseData(new Breakable(true, 14, 0, 0, 0, 0, default, default), new[] { 14 }).SetName("Breakable");
        yield return new TestCaseData(new BreakableActor(true, 15, 0, 0, 0, default, default), new[] { 15 }).SetName("BreakableActor");
        yield return new TestCaseData(new Ms2InteractActor(0, default, default), Array.Empty<int>()).SetName("IdZero");
        yield return new TestCaseData(new ObjectWeapon([1], 0, 0, default, default), Array.Empty<int>()).SetName("NoIdBlock");
    }

    [TestCaseSource(nameof(IdBearingBlocks))]
    public void SpawnIds_ReadEveryIdBearingBlock(MapBlock block, int[] ids) {
        Assert.That(PlayedXBlocks.SpawnIds(block), Is.EqualTo(ids));
    }
}
