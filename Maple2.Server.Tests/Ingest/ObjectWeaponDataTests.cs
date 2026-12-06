using System;
using System.Collections.Generic;
using System.Linq;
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
        // The pass over the pack is shared with the other map data tests (MapXBlockCensus).
        var maps = MapXBlockCensus.Maps();
        if (maps == null) {
            Assert.Ignore("MS2_DATA_FOLDER is not set to a client Data folder");
        }
        if (rows != null) {
            return;
        }

        rows = maps!.SelectMany(map => map.Value.Weapons.Select(cube => new Row(map.Key, cube.ActiveDistance, cube.RespawnTick, cube.SpawnNpcId,
            cube.SpawnNpcCount, cube.SpawnNpcRate, cube.SpawnNpcLifeTick))).ToArray();
    }

    // The client offers every visible weapon cube to pick up, whatever entity class it is (an MS2TriggerCube too, such
    // as the bombs of the Henesys Outpost defence, map 52000120), and sends its cell (RequestCube 0x11). The server
    // answers "There are no objects to lift." for a cell its map has no weapon at (RequestCubeHandler.HandleLiftupObject),
    // so every cube must come through the ingest and the map storage as an ObjectWeapon.
    [Test]
    public void EveryWeaponCube_IsKeptForTheServer() {
        var maps = MapXBlockCensus.Maps()!;
        var lost = new List<string>();
        int cubes = 0;
        var kinds = new Dictionary<string, (int Cubes, int Lost)>();
        foreach ((string xblock, MapXBlockCensus.Map map) in maps) {
            var kept = map.KeptWeapons.ToHashSet();
            foreach (MapXBlockCensus.WeaponCube cube in map.Weapons) {
                cubes++;
                bool isKept = kept.Contains(cube.Position);
                kinds[cube.Kind] = (kinds.GetValueOrDefault(cube.Kind).Cubes + 1, kinds.GetValueOrDefault(cube.Kind).Lost + (isKept ? 0 : 1));
                if (!isKept) {
                    lost.Add($"{xblock} {cube.Kind} {cube.Position}");
                }
            }
        }
        TestContext.Out.WriteLine($"{cubes} weapon cubes on {maps.Count(map => map.Value.Weapons.Count > 0)} xblocks, {lost.Count} not kept "
            + $"on {lost.Select(line => line.Split(' ')[0]).Distinct().Count()} xblocks; by kind "
            + string.Join(", ", kinds.OrderBy(kind => kind.Key).Select(kind => $"{kind.Key} {kind.Value.Cubes}/{kind.Value.Lost} lost")));
        Assert.That(cubes, Is.GreaterThan(0));
        Assert.That(lost, Is.Empty, string.Join("\n", lost.Take(20)));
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
