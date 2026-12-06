using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Maple2.Database.Extensions;
using Maple2.Database.Storage;
using Maple2.Model.Common;
using Maple2.Model.Error;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.PacketHandlers;
using Maple2.Server.Game.Session;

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

    // The field refuses a lift at a weapon cube a trigger keeps hidden (FieldManager.LiftupCube): the Henesys Outpost
    // bombs are hidden until the defence's wall phase shows them.
    [Test]
    public void HiddenTriggerWeaponCube_IsNotLiftable_UntilShown() {
        var weapon = new ObjectWeapon([18100052], 4000, 150, new Vector3(2400, 150, 1950), new Vector3(0, 0, 90));
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<Trigger>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(entities, new TriggerStorage(new Ms2Trigger[] { new Ms2TriggerCube(6000, false, weapon), new Ms2TriggerCube(7, false) }.ToList()));
        var triggers = new TriggerCollection(entities);
        Vector3B cell = weapon.Position;

        Assert.Multiple(() => {
            Assert.That(cell, Is.EqualTo(new Vector3B(16, 1, 13)));
            Assert.That(triggers.HidesWeapon(cell), Is.True, "hidden");
            Assert.That(triggers.HidesWeapon(new Vector3B(0, 0, 0)), Is.False, "no weapon cube there");
        });
        triggers.Cubes[6000].Visible = true;
        Assert.That(triggers.HidesWeapon(cell), Is.False, "shown");
    }

    // The same refusal through the client's lift request (RequestCube 0x11, RequestCubeHandler.HandleLiftupObject) on a
    // field whose map holds the cube: a hidden cube answers "There are no objects to lift." (ResponseCube 0x11 with
    // s_ugcmap_no_cube_to_lift) and the player holds nothing; once a trigger shows it, the same request lifts it.
    [Test]
    public void LiftRequest_AtAHiddenTriggerWeaponCube_IsRefused_UntilShown() {
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        const int itemId = 18100052;
        var test = new TestGameSession();
        test.Start();
        test.Register(TestGameSession.Metadata(itemId) with { Skill = new ItemMetadataSkill(0, 1, 99900937, 1) });
        test.EnterMap(TestGameSession.Map(52000120));
        GameSession session = test.Session;
        FieldManager field = session.Field!;

        var weapon = new ObjectWeapon([itemId], 4000, 150, new Vector3(2400, 150, 1950), new Vector3(0, 0, 90));
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<Trigger>k__BackingField", any)!
            .SetValue(entities, new TriggerStorage(new Ms2Trigger[] { new Ms2TriggerCube(6000, false, weapon) }.ToList()));
        typeof(MapEntityMetadata).GetField("<ObjectWeapons>k__BackingField", any)!
            .SetValue(entities, new Dictionary<Vector3B, ObjectWeapon> { [weapon.Position] = weapon });
        typeof(FieldManager).GetField("<Entities>k__BackingField", any)!.SetValue(field, entities);
        typeof(FieldManager).GetField(nameof(FieldManager.TriggerObjects), any)!.SetValue(field, new TriggerCollection(entities));
        typeof(FieldManager).GetField("liftedCubes", any)!.SetValue(field, new ConcurrentDictionary<Vector3B, long>());
        session.Player.Position = weapon.Position;
        test.TakeSent();

        void Lift() => new RequestCubeHandler { TableMetadata = test.TableMetadata }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteByte(17);
            writer.Write<Vector3B>(weapon.Position);
        }));

        Lift();
        List<byte[]> refused = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(session.HeldLiftup, Is.Null, "hidden");
            Assert.That(refused.Select(packet => (packet[2], packet[3])), Is.EqualTo(new[] { ((byte) 17, (byte) UgcMapError.s_ugcmap_no_cube_to_lift) }));
        });

        field.TriggerObjects.Cubes[6000].Visible = true;
        Lift();
        Assert.Multiple(() => {
            Assert.That(session.HeldLiftup?.ItemId, Is.EqualTo(itemId), "shown");
            Assert.That(test.TakeSent().Select(packet => (packet[2], packet[3])), Does.Contain(((byte) 17, (byte) UgcMapError.s_ugcmap_ok)));
        });
    }
}
