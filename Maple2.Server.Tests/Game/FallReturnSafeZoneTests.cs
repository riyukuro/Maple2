using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Game;

// A player found outside the bounding box is put back on the last ground when it can be stood on. With no ground to go
// back to (never reported, not standable, or already used for a return with no fall return cube stood on since) the
// nearest safe zone is the place, else a player spawn. The last ground is the last sync the client marked with a fall
// return cube's cell, which it does only while standing on that cube.
public class FallReturnSafeZoneTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private TestGameSession test = null!;
    private GameSession session => test.Session;
    private FieldPlayer player => session.Player;

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        FieldManager field = session.Field!;
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(player, field);
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(field, TriggerHallGameTests.FlatNavigation());
        // The metadata of the map is replaced by one with only the box and the zones: the player is outside it.
        var entities = (MapEntityMetadata) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", Any)!.SetValue(entities,
            new Prism(new BoundingBox(new Vector2(-1500, 1500), new Vector2(1500, -1500)), -1000, 3000));
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", Any)!.SetValue(entities, new[] {
            new Ms2SafeZone(new Vector3(200, 100, 0), Vector3.Zero, true),
            new Ms2SafeZone(new Vector3(-900, -900, 0), Vector3.Zero, true),
        });
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(field, entities);
        MapMetadata map = field.Metadata with { Limit = (MapMetadataLimit) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapMetadataLimit)) };
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata))!.SetValue(field, map);
        player.Position = new Vector3(5000, 5000, 0);
    }

    [Test]
    public void NoGroundReported_GoesToTheNearestSafeZone() {
        player.LastGroundPosition = Vector3.Zero;
        player.Position = new Vector3(5000, 5000, 0);
        session.Field!.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(new Vector3(200, 100, 25)));
    }

    [Test]
    public void AStandableLastGround_KeepsTheOldReturn() {
        player.LastGroundPosition = new Vector3(-900, 750, 0);
        player.Position = new Vector3(5000, 5000, 0);
        session.Field!.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(new Vector3(-900, 750, 175)));
    }

    private static readonly Vector3 Cube = new(-900, 750, 0);
    private static readonly Vector3 Out = new(5000, 5000, 0);

    // A state sync as the client sends it: on a fall return cube it carries the cube's cell, else int.MaxValue.
    private void Sync(ActorState state, Vector3 position, bool onCube) {
        typeof(FieldPlayer).GetProperty("StateSyncTimeTracking", Any)!.SetValue(player, 1000L);
        if (typeof(FieldPlayer).GetField("stateSyncDistanceTracking", Any)!.GetValue(player) == null) {
            typeof(FieldPlayer).GetField("stateSyncDistanceTracking", Any)!.SetValue(player, new System.Collections.Generic.Dictionary<ActorState, float>());
        }
        player.OnStateSync(new StateSync { State = state, Position = position, SyncNumber = onCube ? 7 : int.MaxValue });
    }

    // The floor of the last cube is gone (a trigger hid it): the player is sent back once, falls through again with no
    // cube stood on, and the second fall goes to the nearest safe zone instead of the same fall again.
    [Test]
    public void ASecondFallWithNoCubeStoodOn_GoesToTheNearestSafeZone() {
        Sync(ActorState.Idle, Cube, onCube: true);
        Sync(ActorState.Fall, Out, onCube: false);
        Assert.That(player.Position, Is.EqualTo(new Vector3(-900, 750, 175)));
        Sync(ActorState.Fall, new Vector3(-900, 750, 100), onCube: false);
        Sync(ActorState.Fall, Out, onCube: false);

        Assert.That(player.Position, Is.EqualTo(new Vector3(200, 100, 25)));
    }

    // The return landed on the cube (the client marks the sync again): the next fall goes back to it as before.
    [Test]
    public void ACubeStoodOnAfterTheReturn_KeepsTheReturn() {
        Sync(ActorState.Idle, Cube, onCube: true);
        Sync(ActorState.Fall, Out, onCube: false);
        Sync(ActorState.Land, Cube, onCube: true);
        Sync(ActorState.Fall, Out, onCube: false);

        Assert.That(player.Position, Is.EqualTo(new Vector3(-900, 750, 175)));
    }

    // A sync the client sent before it took the move (still outside the box) is the same fall: the same return.
    [Test]
    public void ASyncFromBeforeTheMove_GetsTheSameReturn() {
        Sync(ActorState.Idle, Cube, onCube: true);
        Sync(ActorState.Fall, Out, onCube: false);
        Sync(ActorState.Fall, Out - new Vector3(0, 0, 50), onCube: false);

        Assert.That(player.Position, Is.EqualTo(new Vector3(-900, 750, 175)));
    }

    // A fall sync is never a last ground: the client writes no cube cell while falling.
    [Test]
    public void AFallSyncInTheBox_IsNotALastGround() {
        Sync(ActorState.Idle, Cube, onCube: true);
        Sync(ActorState.Fall, new Vector3(100, 100, 500), onCube: false);

        Assert.That(player.LastGroundPosition, Is.EqualTo(Cube));
    }

    // No ground and no safe zone, as in Blaknov No. 1: Cabin (2000336), entered in the air by the id 0 portal
    // (riyukuro/MS2Godot#214): the field's player spawn. The return to the zero point left the player falling.
    [TestCase(0f, 0f, 0f)]
    [TestCase(9000f, 9000f, 0f)]
    public void NoGroundAndNoSafeZone_GoesToThePlayerSpawn(float x, float y, float z) {
        FieldManager field = session.Field!;
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", Any)!.SetValue(field.Entities, System.Array.Empty<Ms2SafeZone>());
        var spawns = new System.Collections.Concurrent.ConcurrentDictionary<int, FieldPlayerSpawnPoint>();
        spawns[1] = new FieldPlayerSpawnPoint(field, 1, new SpawnPointPC(1, new Vector3(-700, 500, 0), new Vector3(0, 0, 90), true, true), 1);
        typeof(FieldManager).GetField("fieldPlayerSpawnPoints", Any)!.SetValue(field, spawns);
        player.LastGroundPosition = new Vector3(x, y, z);
        player.Position = new Vector3(5000, 5000, 0);
        field.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(new Vector3(-700, 500, 25)));
    }

    // A spawn off the navigation mesh (here 1000 up, over a floor at 900) is placed as field entry places it, when its
    // column has a floor inside the box. With only a floor below the box (or none) the mesh check stays, and the
    // player is not moved, so a spawn in the air cannot drop the player into a new fall on every sync.
    [TestCase(5, true)]
    [TestCase(-10, false)]
    public void ASpawnOffTheMesh_IsPlacedOnlyOverAFloorInTheBox(int floorCell, bool placed) {
        FieldManager field = session.Field!;
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", Any)!.SetValue(field.Entities, System.Array.Empty<Ms2SafeZone>());
        var spawnAt = new Vector3(-700, 500, 1000);
        var spawns = new System.Collections.Concurrent.ConcurrentDictionary<int, FieldPlayerSpawnPoint>();
        spawns[1] = new FieldPlayerSpawnPoint(field, 1, new SpawnPointPC(1, spawnAt, new Vector3(0, 0, 90), true, true), 1);
        typeof(FieldManager).GetField("fieldPlayerSpawnPoints", Any)!.SetValue(field, spawns);
        var cells = new System.Collections.Generic.List<(int, int, int)>();
        for (int x = -6; x <= -4; x++) {
            for (int y = 2; y <= 4; y++) {
                cells.Add((x, y, floorCell));
            }
        }
        field.Navigation.Collision = new FieldCollision(cells, [], []);
        Assert.That(field.ValidPosition(spawnAt), Is.False);
        player.LastGroundPosition = Vector3.Zero;
        player.Position = new Vector3(5000, 5000, 0);
        field.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(placed ? spawnAt + new Vector3(0, 0, 25) : new Vector3(5000, 5000, 0)));
    }
}
