using System.Numerics;
using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Metadata;

namespace Maple2.Server.Tests.Game;

// A trigger cube that is also a weapon cube (MapProperties.IsObjectWeapon) is stored as one map-entity row: the
// trigger cube with its weapon. The map storage takes the weapon from it as from an ObjectWeapon row.
public class TriggerCubeWeaponTests {
    [Test]
    public void StoredTriggerCube_KeepsItsWeapon() {
        var weapon = new ObjectWeapon([18100052], 4000, 150, new Vector3(2400, 150, 1950), new Vector3(0, 0, 90));
        string row = JsonSerializer.Serialize<MapBlock>(new Ms2TriggerCube(5, true, weapon), PropertyBuilderExtensions.Options);
        var cube = (Ms2TriggerCube) JsonSerializer.Deserialize<MapBlock>(row, PropertyBuilderExtensions.Options)!;
        ObjectWeapon? kept = MapEntityStorage.ObjectWeaponOf(cube);
        Assert.Multiple(() => {
            Assert.That((cube.TriggerId, cube.Visible), Is.EqualTo((5, true)));
            Assert.That(kept, Is.Not.Null);
            Assert.That((kept!.ItemIds, kept.RespawnTick, kept.ActiveDistance, kept.Position), Is.EqualTo((new[] { 18100052 }, 4000, 150f, new Vector3(2400, 150, 1950))));
        });
    }

    [Test]
    public void StoredTriggerCube_WithoutWeapon_HasNone() {
        var cube = (Ms2TriggerCube) JsonSerializer.Deserialize<MapBlock>(
            JsonSerializer.Serialize<MapBlock>(new Ms2TriggerCube(6, false), PropertyBuilderExtensions.Options), PropertyBuilderExtensions.Options)!;
        Assert.That(MapEntityStorage.ObjectWeaponOf(cube), Is.Null);
    }
}
