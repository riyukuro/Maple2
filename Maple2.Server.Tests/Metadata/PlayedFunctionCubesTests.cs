using System.Linq;
using Maple2.File.Ingest.Mapper;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Metadata;

// With a played client the function cube is the played client's object data (objectdata.cpp:95-300), and the lighting
// switches 50201169-50201174 are only in the played client. A first effect id no pack has data for keeps the pack's:
// KR Live trophy switch 50770003 names 79070003 (no effect file) where the pack's 90000243 is a buff.
public class PlayedFunctionCubesTests {
    private static FunctionCubeMetadata Cube(int id, int effect) {
        return new FunctionCubeMetadata(id, 0, default, default, default, [], 0, null) {
            FirstEffect = effect == 0 ? null : new FunctionCubeMetadata.FirstEffectData(effect, 1, 0, 0),
        };
    }

    [Test]
    public void PlayedCubesWin_TakesThePlayedObjectData() {
        FunctionCubeMetadata[] pack = [Cube(50770003, 90000243), Cube(50100001, 0), Cube(50100002, 0), Cube(50100003, 90000001), Cube(50100004, 90000002)];
        FunctionCubeMetadata[] played = [Cube(50770003, 79070003), Cube(50100001, 0), Cube(50201169, 0), Cube(50100003, 79000001), Cube(50100004, 79000009)];
        int[] withData = [90000243, 90000001, 79000001];
        var counts = new FunctionCubeMapper.PlayedCubeCounts();

        FunctionCubeMetadata[] cubes = FunctionCubeMapper.PlayedCubesWin(pack, played, withData.Contains, counts).ToArray();

        Assert.Multiple(() => {
            Assert.That(cubes.Select(cube => (cube.Id, cube.FirstEffect?.Id ?? 0)),
                Is.EqualTo(new[] { (50770003, 90000243), (50100001, 0), (50100002, 0), (50100003, 79000001), (50100004, 79000009), (50201169, 0) }));
            Assert.That((counts.Both, counts.Same, counts.PackOnly, counts.Added), Is.EqualTo((4, 2, 1, 1)));
            Assert.That(counts.Fields, Is.EquivalentTo(new System.Collections.Generic.Dictionary<string, int> { ["FirstEffect"] = 2 }));
            Assert.That(counts.AddedIds, Is.EqualTo(new[] { 50201169 }));
            Assert.That(counts.PackEffectKept, Is.EqualTo(new[] { "50770003:90000243" }));
        });
    }

    [Test]
    public void EffectIds_AreTheAdditionalEffectFiles() {
        Assert.That(FunctionCubeMapper.EffectIds(["additionaleffect/90000243.xml", "AdditionalEffect/79000001.xml", "object/50770003.xml", "additionaleffect/x.xml"]),
            Is.EqualTo(new[] { 90000243, 79000001 }));
    }
}
