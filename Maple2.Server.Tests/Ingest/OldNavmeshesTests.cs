using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Maple2.File.Ingest.Helpers;

namespace Maple2.Server.Tests.Ingest;

// An import without --run-navmesh leaves the navmeshes of changed maps as they are, and says so.
public class OldNavmeshesTests {
    private string meshes = null!;
    private string inputs = null!;

    [SetUp]
    public void SetUp() {
        meshes = Directory.CreateTempSubdirectory("ms2-old-navmesh-").FullName;
        inputs = Directory.CreateDirectory(Path.Combine(meshes, "inputs")).FullName;
    }

    [TearDown]
    public void TearDown() => Directory.Delete(meshes, true);

    private void Mesh(string xBlock, bool noted) {
        System.IO.File.WriteAllText(Path.Combine(meshes, $"{xBlock}.navmesh"), "mesh");
        if (noted) {
            System.IO.File.WriteAllText(Path.Combine(inputs, $"{xBlock}-input"), "key");
        }
    }

    private IReadOnlyList<string> Notice(IEnumerable<string> maps, Func<string, bool> isCurrent, bool mapsChanged) =>
        OldNavmeshes.Notice(maps, meshes, inputs, isCurrent, mapsChanged);

    [Test]
    public void AChangedMap_IsNamed() {
        Mesh("02000001_a", true);
        Mesh("02000002_b", true);
        string line = Notice(["02000001_a", "02000002_b", "02000003_none"], map => map != "02000002_b", true).Single();
        Assert.That(line, Does.Contain("of 1 maps").And.Contain("02000002_b").And.Contain("--run-navmesh").And.Not.Contain("02000001_a").And.Not.Contain("02000003_none"));
    }

    [Test]
    public void NothingOld_SaysNothing() {
        Mesh("02000001_a", true);
        Assert.That(Notice(["02000001_a", "02000003_none"], _ => true, true), Is.Empty);
    }

    // The navmeshes that come with the server have no note: it can not be said that they are old, and not that they fit.
    [Test]
    public void AMeshWithoutANote_IsOnlySaid_WhenTheMapsChanged() {
        Mesh("02000001_a", false);
        Func<string, bool> never = _ => throw new InvalidOperationException("there is nothing to compare");
        Assert.Multiple(() => {
            Assert.That(Notice(["02000001_a"], never, false), Is.Empty);
            Assert.That(Notice(["02000001_a"], never, true).Single(), Does.Contain("1 navmeshes have no note").And.Contain("--run-navmesh"));
        });
    }

    [Test]
    public void ALongList_IsCut() {
        string[] maps = Enumerable.Range(1, 12).Select(id => $"020000{id:00}_m").ToArray();
        foreach (string map in maps) {
            Mesh(map, true);
        }
        string line = Notice(maps, _ => false, true).Single();
        Assert.That(line, Does.Contain("of 12 maps").And.Contain("02000010_m and 2 more").And.Not.Contain("02000011_m"));
    }
}
