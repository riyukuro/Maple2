using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Portal id 0 is no portal. An xblock portal without an id is read as id 0, and a portal or a move without a target
// portal names 0 too. Blaknov No. 1's Cargo Car (2000335) portal to the Cabin (2000336) has no target portal; the Cabin
// has a hidden id-less marker outside the train, and the arrival there fell for ever (riyukuro/MS2Godot#214). The
// original server sent the Cabin's player spawn. The positions are the Cabin's.
public class PortalIdZeroTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Vector3 MarkerAt = new(-11600, -1600, 650);
    private static readonly Vector3 SpawnAt = new(-11847.1f, 524.12f, 1250);

    private static Portal Marker(int mapId) => new(0, mapId, 0, PortalType.Field, PortalActionType.Interact, MarkerAt,
        new Vector3(0, 0, 90), new Vector3(150, 150, 150), 0, 0, false, false, true);

    // Portal 7 is one the map lacks, as 33 KR trigger moves name: the arrival is the player spawn too.
    [TestCase(0)]
    [TestCase(7)]
    public void CrossMap_NoTargetPortal_EntersAtThePlayerSpawn(int portalId) {
        Start();
        FieldEntryTests.Complete(Field);
        typeof(FieldManager).GetField("entryLock", Any)!.SetValue(Field, new object());
        test.Session.Animation = new AnimationManager((IActor) test.Session.Player);
        var entities = (MapEntityMetadata) RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<Portals>k__BackingField", Any)!.SetValue(entities,
            new Dictionary<int, Portal> { [0] = Marker(Field.MapId) });
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(Field, entities);
        var spawns = new ConcurrentDictionary<int, FieldPlayerSpawnPoint>();
        spawns[1] = new FieldPlayerSpawnPoint(Field, 1, new SpawnPointPC(0, SpawnAt, new Vector3(0, 0, 90), true, true), 1);
        typeof(FieldManager).GetField("fieldPlayerSpawnPoints", Any)!.SetValue(Field, spawns);

        GameSession session = test.Session;
        FieldPlayer player = Field.SpawnPlayer(session, session.Player.Value, portalId);

        Assert.Multiple(() => {
            Assert.That(Vector3.Distance(player.Position, SpawnAt + new Vector3(0, 0, 25)), Is.LessThan(0.01f), $"{player.Position}");
            Assert.That(Vector3.Distance(player.Rotation, new Vector3(0, 0, 90)), Is.LessThan(0.01f), $"{player.Rotation}");
        });
    }

    // A portal to its own map without a target portal does not take the player to the id-less marker.
    [Test]
    public void SameMap_NoTargetPortal_DoesNotMove() {
        Start();
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", Any)!;
        portals.SetValue(Field, Activator.CreateInstance(portals.FieldType));
        Field.SpawnPortal(new Portal(1, Field.MapId, 0, PortalType.Field, PortalActionType.Interact, Vector3.Zero, Vector3.Zero,
            new Vector3(100, 100, 100), 0, 0, true, true, true), Vector3.Zero);
        Field.SpawnPortal(Marker(Field.MapId), MarkerAt);
        test.TakeSent();

        Assert.That(Field.UsePortal(test.Session, 1, ""), Is.True);

        Assert.That(test.TakeSent().Select(TestGameSession.Op), Does.Not.Contain(SendOp.UserMoveByPortal));
    }

    // A trigger move_to_portal with portal 0 moves no one to an id-less portal; a named portal still moves the player.
    // Both stand on the navmesh, so the old lookup's match of the id-less one moved the player.
    [Test]
    public void TriggerMoveToPortal_PortalZero_DoesNotMove() {
        Start();
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        Field.Players[test.Session.Player.ObjectId] = test.Session.Player;
        FieldInfo portals = typeof(FieldManager).GetField("fieldPortals", Any)!;
        portals.SetValue(Field, Activator.CreateInstance(portals.FieldType));
        var named = new Vector3(100, 100, 0);
        var idless = new Vector3(50, 60, 0);
        Field.SpawnPortal(new Portal(1, Field.MapId, 0, PortalType.Field, PortalActionType.Interact, named, Vector3.Zero,
            new Vector3(100, 100, 100), 0, 0, true, true, true), named);
        Field.SpawnPortal(new Portal(0, Field.MapId, 0, PortalType.Field, PortalActionType.Interact, idless, Vector3.Zero,
            new Vector3(150, 150, 150), 0, 0, false, false, true), idless);
        test.TakeSent();

        context.MoveToPortal(0, 0, 0);
        Assert.That(test.TakeSent().Select(TestGameSession.Op), Does.Not.Contain(SendOp.UserMoveByPortal));

        context.MoveToPortal(0, 1, 0);
        Assert.That(test.TakeSent().Select(TestGameSession.Op), Does.Contain(SendOp.UserMoveByPortal));
    }
}
