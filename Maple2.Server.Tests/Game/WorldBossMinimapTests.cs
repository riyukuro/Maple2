using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// A field boss or world champion that appears while players are in the field: the npc and then its proxy object, from
// which the client's minimap makes the boss icon. KMS2 sends both for every boss of class 4 and up that appears.
public class WorldBossMinimapTests : NpcCastFixture {
    private const int SpawnPoint = 100;

    private void EnterFieldWithASpawnPoint() {
        StartCaster(["Idle_A"]);
        typeof(MapEntityMetadata).GetField("<RegionSpawns>k__BackingField", Any)!.SetValue(Field.Entities, new Dictionary<int, Ms2RegionSpawn> {
            [SpawnPoint] = new(SpawnPoint, false, new Vector3(500, 0, 0), Vector3.Zero),
        });
        test.TakeSent();
    }

    private void AssertNpcThenItsProxy(int objectId) {
        List<byte[]> sent = test.TakeSent().Where(packet => TestGameSession.Op(packet) is SendOp.FieldAddNpc or SendOp.ProxyGameObj).ToList();
        Assert.That(sent.Select(TestGameSession.Op), Is.EqualTo(new[] { SendOp.FieldAddNpc, SendOp.ProxyGameObj }));
        var proxy = new ByteReader(sent[1], 2);
        Assert.That((proxy.ReadByte(), proxy.ReadInt()), Is.EqualTo(((byte) 6, objectId)));
    }

    [Test]
    public void AFieldBossThatAppears_HasItsProxyObject() {
        EnterFieldWithASpawnPoint();
        var boss = new WorldBossMetadata(1000, 100, DateTime.MinValue, DateTime.MaxValue, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero,
            [Field.MapId], [SpawnPoint], [CasterId], 0, true, false, 0f, false, false);

        FieldNpc? npc = Field.SpawnWorldBoss(boss, 1);

        AssertNpcThenItsProxy(npc!.ObjectId);
    }

    [Test]
    public void AWorldChampionThatAppears_HasItsProxyObject() {
        EnterFieldWithASpawnPoint();
        Type host = typeof(FieldManager).GetNestedType("WorldChampionHost", BindingFlags.NonPublic)!;
        var sync = (WorldChampionSync.IHost) Activator.CreateInstance(host, Any, null, [Field], null)!;

        (int ObjectId, long MaxHealth)? champion = sync.Spawn(CasterId, SpawnPoint);

        AssertNpcThenItsProxy(champion!.Value.ObjectId);
    }
}
