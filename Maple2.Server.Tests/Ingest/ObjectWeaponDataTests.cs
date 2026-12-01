using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using Maple2.File.Flat.maplestory2library;
using Maple2.File.IO;
using Maple2.File.Parser.Flat;
using Maple2.File.Parser.MapXBlock;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Ingest;

// Every weapon cube of every xblock (the rows the ingest turns into ObjectWeapon), read from MS2_DATA_FOLDER; without
// it the tests are ignored.
[NonParallelizable]
public class ObjectWeaponDataTests {
    private record Row(string XBlock, float ActiveDistance, int RespawnTick, uint SpawnNpcId, uint SpawnNpcCount, float SpawnNpcRate, int SpawnNpcLifeTick);

    private static Row[]? rows;

    [OneTimeSetUp]
    public void Load() {
        string? root = Environment.GetEnvironmentVariable("MS2_DATA_FOLDER");
        if (string.IsNullOrEmpty(root) || !System.IO.File.Exists(Path.Combine(root, "Resource/Exported.m2d"))) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder");
        }
        if (rows != null) {
            return;
        }

        using var exported = new M2dReader(Path.Combine(root, "Resource/Exported.m2d"));
        var parser = new XBlockParser(exported, new FlatTypeIndex(exported));
        var found = new ConcurrentBag<Row>();
        foreach ((string xblock, var entities) in parser.Parallel()) {
            foreach (IMS2PhysXProp prop in entities.OfType<IMS2PhysXProp>().Where(prop => prop is IMS2MapProperties { IsObjectWeapon: true })) {
                found.Add(new Row(xblock.ToLower(), prop.ObjectWeaponActiveDistance, (int) prop.ObjectWeaponRespawnTick, prop.ObjectWeaponSpawnNpcCode,
                    prop.ObjectWeaponSpawnNpcCount, prop.ObjectWeaponSpawnNpcRate, (int) prop.ObjectWeaponSpawnNpcLifeTick));
            }
        }
        rows = found.ToArray();
    }

    // The server's lift reach (LiftupRules.InReach) takes each cube's own distance: every row has one.
    [Test]
    public void EveryWeaponCube_HasAnActiveDistance() {
        Assert.That(rows, Is.Not.Empty);
        TestContext.Out.WriteLine($"{rows!.Length} weapon cubes on {rows.Select(row => row.XBlock).Distinct().Count()} xblocks; distances "
            + string.Join(", ", rows.GroupBy(row => row.ActiveDistance).OrderBy(group => group.Key).Select(group => $"{group.Key}x{group.Count()}")));
        Assert.That(rows.Where(row => !(row.ActiveDistance > 0)).Select(row => row.XBlock).Distinct(), Is.Empty);
    }

    // A cube that spawns npcs spawns at least one, and each leaves after its life tick (LiftupRules.SpawnLife).
    [Test]
    public void EverySpawningWeaponCube_SpawnsNpcsThatLeave() {
        Row[] spawning = rows!.Where(row => row.SpawnNpcId != 0).ToArray();
        Assert.That(spawning, Is.Not.Empty);
        TestContext.Out.WriteLine($"{spawning.Length} spawning cubes on {spawning.Select(row => row.XBlock).Distinct().Count()} xblocks; "
            + string.Join(", ", spawning.GroupBy(row => (row.SpawnNpcId, row.SpawnNpcCount, row.SpawnNpcRate, row.SpawnNpcLifeTick, row.RespawnTick))
                .OrderBy(group => group.Key.ToString()).Select(group => $"{group.Key}x{group.Count()}")));
        Assert.That(spawning.Where(row => row.SpawnNpcCount < 1).Select(row => row.XBlock).Distinct(), Is.Empty);
        Assert.That(spawning.Where(row => LiftupRules.SpawnLife(row.SpawnNpcLifeTick) <= TimeSpan.Zero).Select(row => row.XBlock).Distinct(), Is.Empty);
    }
}
