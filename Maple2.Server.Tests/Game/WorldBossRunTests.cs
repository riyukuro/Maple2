using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// The run a field's boss counts for. A boss that still stands when its next run is announced (fought past its time, or
// the debug command's) is that run's boss: the World lists the channel for the new run, so it must hear of that run
// when the boss goes. The ids are made up.
public class WorldBossRunTests : NpcCastFixture {
    private const int SpawnPoint = 100;
    private const int RowId = 1000;

    private WorldBossMetadata Boss(int row = RowId) => new(row, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.FromHours(1), TimeSpan.Zero,
        TimeSpan.FromMinutes(5), [Field.MapId], [SpawnPoint], [CasterId], 0, true, false, 0f, false, false);

    private FieldNpc SpawnFor(int run) {
        StartCaster(["Idle_A"]);
        typeof(MapEntityMetadata).GetField("<RegionSpawns>k__BackingField", Any)!.SetValue(Field.Entities, new Dictionary<int, Ms2RegionSpawn> {
            [SpawnPoint] = new(SpawnPoint, false, new Vector3(500, 0, 0), Vector3.Zero),
        });
        var factory = (FieldManager.Factory) RuntimeHelpers.GetUninitializedObject(typeof(FieldManager.Factory));
        GC.SuppressFinalize(factory);
        typeof(FieldManager.Factory).GetField("<World>k__BackingField", Any)!.SetValue(factory, test.World);
        typeof(FieldManager).GetField("<FieldFactory>k__BackingField", Any)!.SetValue(Field, factory);
        return Field.SpawnWorldBoss(Boss(), run)!;
    }

    private (int, int)[] Gone() => test.World.WorldBossesGone.Select(gone => (gone.MetadataId, gone.EventId)).ToArray();

    [TestCase(0)]
    [TestCase(5)]
    public void ABossThatStillStands_CountsForTheNextRun(int before) {
        FieldNpc boss = SpawnFor(before);
        test.TakeSent();

        Assert.That(Field.SpawnWorldBoss(Boss(), 6), Is.Null, "a unique boss is not spawned beside itself");
        Assert.That(Field.GetWorldBossNpc(), Is.SameAs(boss));
        Assert.That(test.TakeSentOps(), Has.None.EqualTo(SendOp.FieldAddNpc));

        boss.WorldBossDeathCallback!(boss);
        Assert.That(Gone(), Is.EqualTo(new[] { (RowId, 6) }));
        Assert.That(Field.GetWorldBossNpc(), Is.Null);
    }

    // The debug command's try beside a run's boss (run 0) and another row's announce leave the boss with its run.
    [TestCase(RowId, 0)]
    [TestCase(RowId + 1, 6)]
    public void AnotherSpawnThatIsRefused_LeavesTheBossWithItsRun(int row, int run) {
        FieldNpc boss = SpawnFor(5);

        Assert.That(Field.SpawnWorldBoss(Boss(row), run), Is.Null);

        boss.WorldBossDeathCallback!(boss);
        Assert.That(Gone(), Is.EqualTo(new[] { (RowId, 5) }));
    }

    // A boss that dies as it is taken away is one boss gone.
    [Test]
    public void ADeathAfterTheDespawn_IsNotToldAgain() {
        FieldNpc boss = SpawnFor(5);

        Field.DespawnWorldBoss();
        boss.WorldBossDeathCallback!(boss);

        Assert.That(Gone(), Is.EqualTo(new[] { (RowId, 5) }));
    }
}
