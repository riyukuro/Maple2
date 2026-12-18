using System.Numerics;
using System.Reflection;
using Maple2.Model.Metadata;
using Maple2.Model.Game;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Game;

// A player found outside the bounding box is put back on the last ground. With no ground to go back to (never
// reported, or the point above it cannot be stood on) the nearest safe zone is the place; a last ground that can be
// stood on keeps the old return.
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
}
