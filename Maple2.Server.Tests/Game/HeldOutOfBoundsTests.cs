using System.Numerics;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Session;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Game;

// A player held on an npc's node is carried by the npc: its synced position can leave the map's box, and that is neither
// a fall (no damage) nor a reason to move it back. The same position in any other state is still a fall, and a hold
// that names no npc is checked as before.
public class HeldOutOfBoundsTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int HolderId = 4001;
    private const int TalkNpcId = 4003;
    private static readonly Vector3 Outside = new(5000, 5000, 0);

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
        var entities = (MapEntityMetadata) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapEntityMetadata));
        typeof(MapEntityMetadata).GetField("<BoundingBox>k__BackingField", Any)!.SetValue(entities,
            new Prism(new BoundingBox(new Vector2(-1500, 1500), new Vector2(1500, -1500)), -1000, 3000));
        typeof(MapEntityMetadata).GetField("<SafeZones>k__BackingField", Any)!.SetValue(entities, new[] {
            new Ms2SafeZone(new Vector3(200, 100, 0), Vector3.Zero, true),
        });
        typeof(FieldManager).GetField("<Entities>k__BackingField", Any)!.SetValue(field, entities);
        // The map has fall damage, so a fall that happened would show as lost hp.
        var limit = (MapMetadataLimit) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MapMetadataLimit));
        typeof(FieldManager).GetField(nameof(FieldManager.Metadata))!.SetValue(field, field.Metadata with { Limit = limit with { FallDamage = true } });
        // The test field is built without its constructor: the npc tables are put in, one live mob and one live npc.
        var mobs = new System.Collections.Concurrent.ConcurrentDictionary<int, FieldNpc>();
        mobs[HolderId] = NewNpc();
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(field, mobs);
        var npcs = new System.Collections.Concurrent.ConcurrentDictionary<int, FieldNpc>();
        npcs[TalkNpcId] = NewNpc();
        typeof(FieldManager).GetField("<Npcs>k__BackingField", Any)!.SetValue(field, npcs);
        typeof(FieldPlayer).GetField("healthSync", Any)!.SetValue(player, new HealthSyncClock());
        typeof(FieldPlayer).GetField("regenClock", Any)!.SetValue(player, new RegenClock());
        typeof(Actor<Player>).GetField("DamageDealers", Any)!.SetValue(player, new System.Collections.Concurrent.ConcurrentDictionary<int, DamageRecordTarget>());
        player.Stats.Values[BasicAttribute.Health].AddTotal(1000 - player.Stats.Values[BasicAttribute.Health].Total);
        player.Stats.Values[BasicAttribute.Health].Add(1000 - player.Stats.Values[BasicAttribute.Health].Current);
        player.LastGroundPosition = Vector3.Zero;
        player.Position = Outside;
    }

    private static FieldNpc NewNpc() => (FieldNpc) System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(FieldNpc));

    private void Set(ActorState state, int actorId) {
        typeof(FieldPlayer).GetField("state", Any)!.SetValue(player, state);
        typeof(FieldPlayer).GetField("<StateActorId>k__BackingField", Any)!.SetValue(player, actorId);
    }

    [TestCase(HolderId)]
    [TestCase(TalkNpcId)]
    public void HeldOnAnNpc_StaysWhereItSyncs_NoDamage(int holder) {
        Set(ActorState.Hold, holder);
        long hp = player.Stats.Values[BasicAttribute.Health].Current;
        session.Field!.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(Outside));
        Assert.That(player.Stats.Values[BasicAttribute.Health].Current, Is.EqualTo(hp));
    }

    [Test]
    public void ReleasedOutside_IsReturnedAsBefore() {
        Set(ActorState.Hold, HolderId);
        session.Field!.EnsurePlayerPosition(player);
        Assert.That(player.Position, Is.EqualTo(Outside));

        Set(ActorState.Fall, 0);
        session.Field!.EnsurePlayerPosition(player);
        Assert.That(player.Position, Is.EqualTo(new Vector3(200, 100, 25)));
    }

    // The same position in a normal state, and a hold that names no npc (another player, or nothing), is moved.
    [TestCase(ActorState.Idle, 0)]
    [TestCase(ActorState.Fall, HolderId)]
    [TestCase(ActorState.Hold, 0)]
    [TestCase(ActorState.Hold, HolderId + 1)]
    public void NotHeldOnAnNpc_IsMoved(ActorState state, int actorId) {
        Set(state, actorId);
        long hp = player.Stats.Values[BasicAttribute.Health].Current;
        session.Field!.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(new Vector3(200, 100, 25)));
        Assert.That(player.Stats.Values[BasicAttribute.Health].Current, Is.LessThan(hp));
    }

    // The npc died while the player was carried outside the box. The client leaves a hold on a dead target
    // (StateHold::vfunc_3, stateholddata.cpp:212), but the corpse stays in the field until it is removed: a sync that
    // still names it is a fall like any other.
    [Test]
    public void HeldOnADeadNpc_IsMoved() {
        Set(ActorState.Hold, HolderId);
        session.Field!.EnsurePlayerPosition(player);
        Assert.That(player.Position, Is.EqualTo(Outside));

        typeof(Actor<Npc>).GetProperty(nameof(FieldNpc.IsDead), Any)!.SetValue(session.Field!.Mobs[HolderId], true);
        long hp = player.Stats.Values[BasicAttribute.Health].Current;
        session.Field!.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(new Vector3(200, 100, 25)));
        Assert.That(player.Stats.Values[BasicAttribute.Health].Current, Is.LessThan(hp));
    }

    // The npc was taken out of the field (removed, or the player is on another map): no longer held.
    [Test]
    public void HeldOnARemovedNpc_IsMoved() {
        Set(ActorState.Hold, HolderId);
        session.Field!.Mobs.TryRemove(HolderId, out _);
        long hp = player.Stats.Values[BasicAttribute.Health].Current;
        session.Field!.EnsurePlayerPosition(player);

        Assert.That(player.Position, Is.EqualTo(new Vector3(200, 100, 25)));
        Assert.That(player.Stats.Values[BasicAttribute.Health].Current, Is.LessThan(hp));
    }
}
