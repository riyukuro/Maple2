using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Caching;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Trigger;
using Maple2.Server.Game.Util;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace Maple2.Server.Tests.Game;

// The trigger rows that spawn real npcs (FieldManager.SpawnNpc), on a field with the flat test navmesh of
// TriggerHallGameTests and an npc table of made-up npcs.
public class TriggerNpcSpawnTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int MobId = 21000001;
    private const int FriendId = 11000001;

    private void StartSpawns(params SpawnPointNPC[] spawns) {
        Start();
        test.Session.Player.Position = new Vector3(100, 200, 0);
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        // A spawn checks the field's broken breakables (none here).
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        // A spawned npc's movement makes its debug markers (MovementState.InitDebugMarker) from these items.
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            NpcTable(Npc(MobId, 0), Npc(FriendId, 1), Npc(Constant.DummyNpcMale, 1), Npc(Constant.DummyNpcFemale, 1)));
        typeof(MapEntityMetadata).GetField("<NpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities, spawns.ToList());
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities, new Dictionary<int, EventSpawnPointNPC>());
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData>());
    }

    internal static NpcMetadata Npc(int id, int friendly) {
        var basic = new NpcMetadataBasic(friendly, 0, 0, 0, 0, 0, 0, 1, 1, false, 0, 0, 0, 0, [], [], 0);
        var stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100 }, [], [], [], []);
        return new NpcMetadata(id, "npc", "", new NpcMetadataModel("test_model", 1, 1), stat, basic,
            new NpcMetadataDistance(0, 0, 0, 0, 0, 0, 0), new NpcMetadataSkill([], 0),
            new NpcMetadataProperty([], new NpcMetadataCapsule(10, 100), null),
            new NpcMetadataDropInfo(0, 0, [], [], [], [], []), new NpcMetadataAction(0, 100, 100, [], 0, ""),
            new NpcMetadataDead(0, 0, 0, 0, 0), null, new NpcMetadataLookAtTarget("", false, false));
    }

    // The npc table without a database: the npcs and the model's (empty) animation are in its caches.
    internal static NpcMetadataStorage NpcTable(params NpcMetadata[] npcs) {
        var storage = (NpcMetadataStorage) RuntimeHelpers.GetUninitializedObject(typeof(NpcMetadataStorage));
        var cache = new LRUCache<int, NpcMetadata>(100, 5);
        foreach (NpcMetadata npc in npcs) {
            cache.AddReplace(npc.Id, npc);
        }
        typeof(MetadataStorage<int, NpcMetadata>).GetField("Cache", Any)!.SetValue(storage, cache);
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model", new Dictionary<string, AnimationSequenceMetadata>()));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(storage, animations);
        typeof(NpcMetadataStorage).GetField("tagLookup", Any)!.SetValue(storage, new Dictionary<string, HashSet<int>>());
        typeof(NpcMetadataStorage).GetField("subTagLookup", Any)!.SetValue(storage, new Dictionary<string, HashSet<int>>());
        return storage;
    }

    private static SpawnPointNPC Spawn(int id, Vector3 position, params SpawnPointNPCListEntry[] npcs) {
        return new SpawnPointNPC("", id, position, new Vector3(0, 0, 90), true, false, 0, npcs.ToList(), 0, null);
    }

    // spawn_npc_range (119): each spawn point of range_ids spawns its npcs at its position, each npc carries the
    // spawn id and the score; a mob goes to the mobs, a friendly npc to the npcs, both are sent to the field.
    [Test]
    public void SpawnNpcRange_SpawnsEachPoint() {
        StartSpawns(Spawn(5, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 2)),
            Spawn(6, new Vector3(-300, 0, 0), new SpawnPointNPCListEntry(FriendId, 1)),
            Spawn(7, new Vector3(0, 300, 0), new SpawnPointNPCListEntry(MobId, 1)));

        Action("""<action name="spawn_npc_range" range_ids="5,6" is_auto_targeting="0" score="300" />""");

        Assert.That(Field.Mobs.Values.Select(npc => (npc.Value.Metadata.Id, npc.SpawnPointId, npc.TriggerScore, npc.Position)),
            Is.EqualTo(new[] { (MobId, 5, 300, new Vector3(300, 0, -1)), (MobId, 5, 300, new Vector3(300, 0, -1)) }));
        Assert.That(Field.Npcs.Values.Select(npc => (npc.Value.Metadata.Id, npc.SpawnPointId, npc.TriggerScore, npc.Position)),
            Is.EqualTo(new[] { (FriendId, 6, 300, new Vector3(-300, 0, -1)) }));
        Assert.That(Sent(SendOp.FieldAddNpc), Has.Count.EqualTo(3));
    }

    // random_pick_count picks that many of the spawn points; an unknown spawn id spawns nothing.
    [Test]
    public void SpawnNpcRange_RandomPickCount() {
        StartSpawns(Spawn(5, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)),
            Spawn(6, new Vector3(-300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)),
            Spawn(7, new Vector3(0, 300, 0), new SpawnPointNPCListEntry(MobId, 1)));

        Action("""<action name="spawn_npc_range" range_ids="5,6,7" random_pick_count="2" />""");
        Assert.That(Field.Mobs.Values.Select(npc => npc.SpawnPointId).Distinct().Count(), Is.EqualTo(2));
        Assert.That(Field.Mobs, Has.Count.EqualTo(2));

        Action("""<action name="spawn_npc_range" range_ids="9" />""");
        Assert.That(Field.Mobs, Has.Count.EqualTo(2));
    }

    // spawn_monster on a plain point keeps to the point's NpcCount: two of its three listed npcs (02020051's points list
    // ten npcs with NpcCount 5).
    [Test]
    public void SpawnMonster_PlainPointKeepsToItsNpcCount() {
        StartSpawns(new SpawnPointNPC("", 5, new Vector3(300, 0, 0), new Vector3(0, 0, 90), true, false, 0,
            [new SpawnPointNPCListEntry(MobId, 2), new SpawnPointNPCListEntry(FriendId, 1)], 0, null, 2));

        Action("""<action name="spawn_monster" spawn_ids="5" />""");
        Assert.That(Field.Mobs.Count + Field.Npcs.Count, Is.EqualTo(2));
        Assert.That(Sent(SendOp.FieldAddNpc), Has.Count.EqualTo(2));
    }

    // spawn_monster's auto_target changes nothing sent: an npc at an event point plays the point's sequence in the spawn
    // state with 0, with 1 and without the attribute (457 KR rows), as KMS2 and GMS2 do, and its talk is not held back.
    // Before, 1 and a missing value put the point's animation on the npc, which also kept its talk motion off.
    [Test]
    public void SpawnMonster_AutoTargetLeavesTheSpawnAlone() {
        StartSpawns();
        var spawn = new EventSpawnPointNPC("", 5, new Vector3(300, 0, 0), new Vector3(0, 0, 90), true, false, 0, 1,
            [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, "Regen_A");
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> { [5] = spawn });

        Action("""<action name="spawn_monster" spawn_ids="5" />""");
        Action("""<action name="spawn_monster" spawn_ids="5" auto_target="0" />""");
        Action("""<action name="spawn_monster" spawn_ids="5" auto_target="1" />""");
        Assert.That(Field.Mobs.Values.OrderBy(npc => npc.ObjectId).Select(npc => (npc.SpawnAnimation, npc.SpawnPointSequence)),
            Is.EqualTo(new[] { ("", "Regen_A"), ("", "Regen_A"), ("", "Regen_A") }));
    }

    // spawn_npc_range's is_auto_targeting is read and left the same way (KR rows write it: 67 with 1, 54 with 0).
    [Test]
    public void SpawnNpcRange_AutoTargetingLeavesTheSpawnAlone() {
        StartSpawns();
        var spawn = new EventSpawnPointNPC("", 5, new Vector3(300, 0, 0), new Vector3(0, 0, 90), true, false, 0, 1,
            [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, "Regen_A");
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> { [5] = spawn });

        Action("""<action name="spawn_npc_range" range_ids="5" is_auto_targeting="1" />""");
        Action("""<action name="spawn_npc_range" range_ids="5" is_auto_targeting="0" />""");
        Assert.That(Field.Mobs.Values.OrderBy(npc => npc.ObjectId).Select(npc => (npc.SpawnAnimation, npc.SpawnPointSequence)),
            Is.EqualTo(new[] { ("", "Regen_A"), ("", "Regen_A") }));
    }

    // A trigger's npc at an event spawn point stays in the spawn state (17) for 400 ms and its sequence's length, sends one
    // state 0 entry with sequence -1 on the spawn's serial, then goes to idle on a new serial, as KMS2 does (17 > 0 > 1).
    // A model without the point's sequence holds 400 ms and its spawn entries carry -1. Ticks of 100 ms.
    [TestCase(true, 14)]
    [TestCase(false, 4)]
    public void SpawnMonster_EventPointSpawnStateEndsWithStateZeroOnItsSerial(bool modelHasSequence, int spawnTicks) {
        StartSpawns();
        var spawn = new EventSpawnPointNPC("", 5, new Vector3(300, 0, 0), new Vector3(0, 0, 90), true, false, 0, 1,
            [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, "Regen_A");
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> { [5] = spawn });
        NpcMetadataStorage table = NpcTable(Npc(MobId, 0));
        string[] sequences = modelHasSequence ? ["Idle_A", "Regen_A"] : ["Idle_A"];
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model",
            sequences.Select((name, i) => new AnimationSequenceMetadata(name, (short) i, 1f, [new AnimationKey("end", 1f)])).ToDictionary(sequence => sequence.Name)));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(table, animations);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, table);

        Action("""<action name="spawn_monster" spawn_ids="5" auto_target="0" />""");
        FieldNpc npc = Field.Mobs.Values.Single();
        Assert.That(npc.SpawnPointSequence, Is.EqualTo("Regen_A"));

        var wire = new List<(ActorState state, short sequence, short serial)>();
        long tick = Field.FieldTick;
        for (int step = 0; step < 25; step++) {
            tick += 100;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            Field.Scheduler.InvokeAll();
            npc.Update(tick);
            bool end = npc.MovementState.SpawnEnding;
            ActorState state = NpcControlRules.WireState(npc.MovementState.State, false, false, end);
            short sequence = npc.MovementState.State == ActorState.Spawn
                ? NpcControlRules.SpawnSequenceId(npc.MovementState.SpawnPlays, end, npc.Animation.PlayingSequence?.Id ?? -1)
                : npc.Animation.PlayingSequence?.Id ?? -1;
            wire.Add((state, sequence, npc.SequenceCounter));
        }

        short regen = (short) (modelHasSequence ? 1 : -1);
        var spawnEntries = wire.Take(spawnTicks).ToList();
        Assert.Multiple(() => {
            Assert.That(spawnEntries.All(entry => entry.state == ActorState.Spawn && entry.sequence == regen), Is.True, string.Join(" ", wire));
            Assert.That(spawnEntries.Select(entry => entry.serial).Distinct().Count(), Is.EqualTo(1));
            Assert.That(wire[spawnTicks], Is.EqualTo((ActorState.None, (short) -1, spawnEntries[0].serial)), string.Join(" ", wire));
            Assert.That(wire[spawnTicks + 1].state, Is.EqualTo(ActorState.Idle));
            Assert.That(wire[spawnTicks + 1].serial, Is.EqualTo((short) (spawnEntries[0].serial + 1)));
        });
    }

    // spawn_monster's delay (arg3) does not hold the spawn back: the original server adds the npc on the tick the state runs (52010026's
    // Peachy, 30000, with the second scene's camera; its 111-125, 5000 and 6000, on one tick), so she is there for the
    // scene that shows her. Before, the npc came 30 s later, after that scene had ended.
    [Test]
    public void SpawnMonster_DelaySpawnsAtOnce() {
        StartSpawns();
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> {
                [1000] = new("", 1000, new Vector3(300, 0, 0), default, true, false, 0, 1, [new SpawnPointNPCListEntry(FriendId, 1)], 0, 0, ""),
                [111] = new("", 111, new Vector3(-300, 0, 0), default, true, false, 0, 1, [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, ""),
            });

        Action("""<action name="spawn_monster" spawn_ids="1000" auto_target="0" delay="30000" />""");
        Action("""<action name="spawn_monster" spawn_ids="111" auto_target="0" delay="6000" />""");
        Assert.That(Field.Npcs.Values.Select(npc => npc.SpawnPointId), Is.EqualTo(new[] { 1000 }));
        Assert.That(Field.Mobs.Values.Select(npc => npc.SpawnPointId), Is.EqualTo(new[] { 111 }));
        Assert.That(Sent(SendOp.FieldAddNpc), Has.Count.EqualTo(2));
        Assert.That(context.Events.Count, Is.EqualTo(0), "nothing waits on the script's queue");
    }

    // A monster 300 from the player at event point 5, spawned by spawn_monster with the delay; step(n) runs n field
    // ticks of 100 ms.
    private FieldNpc DelayedMob(int delay, out Action<int> step) {
        StartSpawns();
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> {
                [5] = new("", 5, new Vector3(300, 0, 0), default, true, false, 0, 1, [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, ""),
            });
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            NpcTable(Npc(MobId, 0) with { Distance = new NpcMetadataDistance(0, 1000, 300, 300, 1000, 300, 300) }));
        Field.Players[test.Session.Player.ObjectId] = test.Session.Player;

        Action($"""<action name="spawn_monster" spawn_ids="5" auto_target="0" delay="{delay}" />""");
        FieldNpc npc = Field.Mobs.Values.Single();
        long tick = Field.FieldTick;
        step = count => {
            for (int i = 0; i < count; i++) {
                tick += 100;
                typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
                Field.Scheduler.InvokeAll();
                npc.Update(tick);
            }
        };
        return npc;
    }

    // The delay holds the npc's own choices instead: the original server keeps 52000150's 400-404 (21000) from battle
    // until 22-23 s after their add, and 52010026's npcs of 5000 and 6000 go into battle 6-9 s after the add where the
    // same map's npcs of 0 take 3 s. The monster takes no target until the delay has passed, then takes the player
    // within 1.5 s; one without a delay takes it at once.
    [TestCase(0)]
    [TestCase(5000)]
    [TestCase(21000)]
    public void SpawnMonster_DelayHoldsTheNpcUntilItPasses(int delay) {
        FieldNpc npc = DelayedMob(delay, out Action<int> step);
        if (delay > 0) {
            step(delay / 100 - 1);
            Assert.That(npc.BattleState.Target, Is.Null);
            step(16);
        } else {
            step(15);
        }
        Assert.That(npc.BattleState.Target, Is.SameAs(test.Session.Player));
    }

    // Chosen here: a hit ends the hold, and the hit npc fights at once.
    [Test]
    public void SpawnMonster_DelayHitEndsTheHold() {
        FieldNpc npc = DelayedMob(30000, out Action<int> step);
        step(5);
        Assert.That(npc.BattleState.Target, Is.Null);

        var property = (SkillMetadataProperty) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataProperty));
        var skill = new SkillMetadata(1, 1, null, property, null!, null!);
        var attack = (SkillMetadataAttack) RuntimeHelpers.GetUninitializedObject(typeof(SkillMetadataAttack)) with {
            CompulsionTypes = [],
            Damage = new SkillMetadataDamage(Count: 1, Rate: 0, HitSpeed: 0, HitDelay: 0, IsConstDamage: true, Value: 1,
                DamageByTargetMaxHp: 0, SuperArmorBreak: false, Push: null),
        };
        npc.ApplyDamage(test.Session.Player, new DamageRecord(skill, attack), attack);
        Assert.That(npc.AiHoldUntilTick, Is.EqualTo(0));
        // The hit's reaction is not under test (the test field has no map property): it leaves the queue first.
        var hits = (NpcControlRules.PendingHits) typeof(MovementState).GetField("pendingHits", Any)!.GetValue(npc.MovementState)!;
        hits.Apply((_, _) => true);
        step(6);
        Assert.That(npc.BattleState.Target, Is.SameAs(test.Session.Player));
    }

    // An event point left at NpcCount 0 (the flat default) spawns its whole list: 02000384_bf's 402 is the barricade
    // fight its script waits on with monster_dead, 02000294_bf's 3018 lists one npc at 3.
    [Test]
    public void SpawnMonster_EventPointAtZeroSpawnsItsList() {
        StartSpawns();
        var spawn = new EventSpawnPointNPC("", 402, new Vector3(300, 0, 0), new Vector3(0, 0, 90), true, true, 0, 0,
            [new SpawnPointNPCListEntry(MobId, 2), new SpawnPointNPCListEntry(FriendId, 1)], 0, 0, "");
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> { [402] = spawn });

        Action("""<action name="spawn_monster" spawn_ids="402" />""");
        Assert.That(Field.Mobs, Has.Count.EqualTo(2));
        Assert.That(Field.Npcs, Has.Count.EqualTo(1));
    }

    // An event spawn point's PatrolData goes with the npc a trigger creates there (52020036_qd's 10060: created by
    // spawn_monster, never given a move order); a point without one leaves the npc to its routines.
    [Test]
    public void SpawnMonster_WalksThePointsPatrol() {
        StartSpawns();
        var patrol = new MS2PatrolData("6f2c145f8a4d4a08a2206eab6df9b65b", "LoudFist_Ending_PatrolData_0", false, 1, false,
            [new MS2WayPoint("w1", true, new Vector3(500, 0, 0), Vector3.Zero, "", "", 0, false)]);
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData> { patrol });
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities,
            new Dictionary<int, EventSpawnPointNPC> {
                [5] = new("", 5, new Vector3(300, 0, 0), default, true, false, 0, 1, [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, "",
                    "6f2c145f8a4d4a08a2206eab6df9b65b"),
                [6] = new("", 6, new Vector3(-300, 0, 0), default, true, false, 0, 1, [new SpawnPointNPCListEntry(MobId, 1)], 0, 0, ""),
            });

        Action("""<action name="spawn_monster" spawn_ids="5,6" />""");
        Assert.That(Field.Mobs.Values.OrderBy(npc => npc.SpawnPointId).Select(npc => npc.Patrol), Is.EqualTo(new[] { patrol, null }));
    }

    // move_user_path (366): each player gets a dummy npc of their gender at their position that walks the named
    // patrol, and is told to follow it (FollowNpc); a path the map lacks spawns nothing.
    [Test]
    public void MoveUserPath_PlayerFollowsADummyNpc() {
        StartSpawns();
        var patrol = new MS2PatrolData("uuid", "MS2PatrolData_101", false, 1, false,
            [new MS2WayPoint("w1", true, new Vector3(500, 0, 0), Vector3.Zero, "", "", 0, false)]);
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData> { patrol });

        Action("""<action name="move_user_path" patrol_name="MS2PatrolData_102" />""");
        Assert.That(Field.Npcs, Is.Empty);
        Assert.That(test.TakeSent(), Is.Empty);

        Action("""<action name="move_user_path" patrol_name="MS2PatrolData_101" />""");
        FieldNpc dummy = Field.Npcs.Values.Single();
        int dummyId = test.Session.Player.Value.Character.Gender is Gender.Female ? Constant.DummyNpcFemale : Constant.DummyNpcMale;
        Assert.That((dummy.Value.Metadata.Id, dummy.Position, dummy.Patrol), Is.EqualTo((dummyId, new Vector3(100, 200, -1), patrol)));
        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.Where(packet => TestGameSession.Op(packet) == SendOp.FollowNpc).Select(packet => BitConverter.ToInt32(packet, 2)),
            Is.EqualTo(new[] { dummy.ObjectId }));
        Assert.That(sent.Count(packet => TestGameSession.Op(packet) == SendOp.FieldAddNpc), Is.EqualTo(1));
    }

    // A talk goes on while the server moves its player (NpcPlace): a path the player walks counts, a path the map lacks
    // does not.
    [Test]
    public void MoveUserPath_CountsAsAMoveOfTheServer() {
        StartSpawns();
        var patrol = new MS2PatrolData("uuid", "MS2PatrolData_101", false, 1, false,
            [new MS2WayPoint("w1", true, new Vector3(500, 0, 0), Vector3.Zero, "", "", 0, false)]);
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData> { patrol });
        int moves = test.Session.Player.ServerMoves;

        Action("""<action name="move_user_path" patrol_name="MS2PatrolData_102" />""");
        Assert.That(test.Session.Player.ServerMoves, Is.EqualTo(moves));
        Action("""<action name="move_user_path" patrol_name="MS2PatrolData_101" />""");
        Assert.That(test.Session.Player.ServerMoves, Is.EqualTo(moves + 1));
    }

    // patrol_condition_user (11 KR uses, effects 73000005-73000008): a player with the additional effect walks the path
    // behind a dummy npc, as move_user_path moves one; without the effect nobody moves.
    [Test]
    public void PatrolConditionUser_ThePlayerWithTheEffect() {
        StartSpawns();
        var patrol = new MS2PatrolData("uuid", "MS2PatrolData_01", false, 1, false,
            [new MS2WayPoint("w1", true, new Vector3(500, 0, 0), Vector3.Zero, "", "", 0, false)]);
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData> { patrol });
        WithEffect(73000005);
        test.Session.Player.Buffs.AddBuff(test.Session.Player, test.Session.Player, 73000005, 1, Field.FieldTick);

        Action("""<action name="patrol_condition_user" patrol_name="MS2PatrolData_01" patrol_index="1" additional_effect_id="73000006" />""");
        Assert.That(Field.Npcs, Is.Empty);

        Action("""<action name="patrol_condition_user" patrol_name="MS2PatrolData_01" patrol_index="1" additional_effect_id="73000005" />""");
        FieldNpc dummy = Field.Npcs.Values.Single();
        Assert.That((dummy.Position, dummy.Patrol), Is.EqualTo((new Vector3(100, 200, -1), patrol)));
        Assert.That(Sent(SendOp.FollowNpc).Select(reader => reader.ReadInt()), Is.EqualTo(new[] { dummy.ObjectId }));
    }

    // wedding_user_to_patrol (24): the groom or the bride of the room's ceremony walks the path behind a dummy npc,
    // as move_user_path moves a player; the other role, or a room without a ceremony, moves no one.
    [Test]
    public void WeddingUserToPatrol_TheRolePlayer() {
        StartSpawns();
        var patrol = new MS2PatrolData("uuid", "MS2PatrolData_101", false, 1, false,
            [new MS2WayPoint("w1", true, new Vector3(500, 0, 0), Vector3.Zero, "", "", 0, false)]);
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData> { patrol });
        long groom = test.Session.CharacterId;

        Action("""<action name="wedding_user_to_patrol" patrol_name="MS2PatrolData_101" entry_type="Groom" patrol_index="1" />""");
        Field.Wedding = new WeddingCeremony(1, groom, groom + 1, groom);
        Action("""<action name="wedding_user_to_patrol" patrol_name="MS2PatrolData_101" entry_type="Bride" patrol_index="2" />""");
        Assert.That(Field.Npcs, Is.Empty);

        Action("""<action name="wedding_user_to_patrol" patrol_name="MS2PatrolData_101" entry_type="Groom" patrol_index="1" />""");
        FieldNpc dummy = Field.Npcs.Values.Single();
        Assert.That((dummy.Position, dummy.Patrol), Is.EqualTo((new Vector3(100, 200, -1), patrol)));
        Assert.That(Sent(SendOp.FollowNpc).Select(reader => reader.ReadInt()), Is.EqualTo(new[] { dummy.ObjectId }));
    }

    // The Dark Stream run as 02000350_bf drives it: start_game (the rounds), start_round (round, penalty),
    // dark_stream_spawn_monster (98 KR uses: spawns the points, each worth the score once its monsters are dead),
    // clear_round (55): a round before the last only counts, the last one ends the run with the table's reward
    // and the result (DarkStream mode 2: score, best, exp, meso, habi, item count).
    [Test]
    public void DarkStream_RunOfTwoRounds() {
        StartSpawns(Spawn(101001, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 2)));
        test.SetTable(new DarkStreamTable(new Dictionary<int, DarkStreamTable.Entry> {
            [1] = new(1, 0, 50, 0, []),
            [2] = new(2, 0, 100, 0, []),
        }));
        long meso = test.Session.Currency.Meso;

        Action("""<action name="dark_stream_start_game" type="StartGame" round="2" />""");
        Assert.That(Sent(SendOp.DarkStream).Single().ReadByte(), Is.EqualTo(0));
        Action("""<action name="dark_stream_start_round" type="StartRound" round="1" ui_duration="3000" damage_penalty="5" />""");
        Assert.That((Field.DarkStream!.Round, Field.DarkStream.DamagePenalty), Is.EqualTo((1, 5)));

        Action("""<action name="dark_stream_spawn_monster" type="SpawnMonster" score="6000" spawn_ids="101001" />""");
        Assert.That(Field.Mobs.Values.Select(npc => npc.SpawnPointId), Is.EqualTo(new[] { 101001, 101001 }));
        Assert.That((Field.DarkStream.SpawnCleared(101001), Field.DarkStream.Score), Is.EqualTo((true, 6000)));

        Action("""<action name="dark_stream_clear_round" type="ClearRound" round="1" />""");
        Assert.That((Field.DarkStream.RoundsCleared, Field.DarkStream.Ended), Is.EqualTo((1, false)));
        Assert.That(Sent(SendOp.DarkStream), Is.Empty);

        Action("""<action name="dark_stream_clear_round" type="ClearRound" round="2" />""");
        ByteReader result = Sent(SendOp.DarkStream).Single();
        Assert.That((result.ReadByte(), result.ReadInt(), result.ReadInt(), result.ReadInt(), result.ReadInt(), result.ReadInt(), result.ReadByte()),
            Is.EqualTo(((byte) 2, 6000, 0, 0, 100, 0, (byte) 0)));
        Assert.That((Field.DarkStream.Ended, test.Session.Currency.Meso - meso), Is.EqualTo((true, 100L)));
    }

    // A Dark Stream group point (03100001: tag dungeon, groups of 12/6/3 at weight 1 each): the spawn picks a group and
    // spawns its count of the group's npcs, each with the spawn id, and the point takes the score as the plain points do.
    [Test]
    public void DarkStream_GroupPointSpawnsThePickedGroup() {
        StartSpawns();
        typeof(MapEntityMetadata).GetField("<EventNpcSpawns>k__BackingField", Any)!.SetValue(Field.Entities, new Dictionary<int, EventSpawnPointNPC> {
            [1001] = new EventSpawnGroupNPC("", 1001, new Vector3(300, 0, 0), default, true, false, 0, 1, 0, 0, "", "dungeon",
                [new SpawnGroupEntry(1, 3, 1, [MobId])]),
        });
        test.SetTable(new DarkStreamTable(new Dictionary<int, DarkStreamTable.Entry> { [1] = new(1, 0, 50, 0, []) }));

        Action("""<action name="dark_stream_start_game" type="StartGame" round="1" />""");
        Action("""<action name="dark_stream_spawn_monster" type="SpawnMonster" score="6000" spawn_ids="1001" />""");
        Assert.That(Field.Mobs.Values.Select(npc => (npc.Value.Metadata.Id, npc.SpawnPointId)), Is.EqualTo(Enumerable.Repeat((MobId, 1001), 3)));
        Assert.That((Field.DarkStream!.SpawnCleared(1001), Field.DarkStream.Score), Is.EqualTo((true, 6000)));
    }

    // init_npc_rotation (10 KR uses; 02020019_bf spawn_ids="102,103"): the npcs of each listed spawn point turn back
    // to the spawn point's rotation; an npc of another spawn point keeps its own.
    [Test]
    public void InitNpcRotation_TurnsBackToTheSpawnPoint() {
        StartSpawns(Spawn(102, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)),
            Spawn(103, new Vector3(-300, 0, 0), new SpawnPointNPCListEntry(FriendId, 1)),
            Spawn(104, new Vector3(0, 300, 0), new SpawnPointNPCListEntry(MobId, 1)));
        Action("""<action name="spawn_monster" spawn_ids="102,103,104" />""");
        foreach (FieldNpc npc in Field.EnumerateNpcs()) {
            npc.Rotation = new Vector3(0, 0, 10);
        }

        Action("""<action name="init_npc_rotation" spawn_ids="102,103" />""");
        Assert.That(Field.EnumerateNpcs().OrderBy(npc => npc.SpawnPointId).Select(npc => (npc.SpawnPointId, MathF.Round(npc.Rotation.Z))),
            Is.EqualTo(new[] { (102, 90f), (103, 90f), (104, 10f) }));
    }

    // move_npc_to_pos (9, 02020111_bf movement_01): the npcs of the spawn point are put at pos facing rot; the
    // script also writes pos with spaces after the commas.
    [Test]
    public void MoveNpcToPos_PutsTheSpawnPointsNpcs() {
        StartSpawns(Spawn(101, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)),
            Spawn(102, new Vector3(-300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)));
        Action("""<action name="spawn_monster" spawn_ids="101,102" />""");

        Action("""<action name="move_npc_to_pos" pos="-3743,294,1651" rot="0,0,45" spawn_id="101" />""");
        Assert.That(Field.EnumerateNpcs().OrderBy(npc => npc.SpawnPointId).Select(npc => (npc.Position, MathF.Round(npc.Rotation.Z))),
            Is.EqualTo(new[] { (new Vector3(-3743, 294, 1651), 45f), (new Vector3(-300, 0, -1), 90f) }));

        Action("""<action name="move_npc_to_pos" pos="-13, 288, 1951" rot="0,0,45" spawn_id="101" />""");
        Assert.That(Field.EnumerateNpcs().Single(npc => npc.SpawnPointId == 101).Position, Is.EqualTo(new Vector3(-13, 288, 1951)));
    }

    // move_npc_to_pos puts the npc where a spawn at the point would stand (FieldManager.NpcStand), the agent with it, and
    // the client gets the place this tick: a point over the mesh but high above its floor (a flier's) kept the height
    // the navmesh snap gave, which dropped the npc to the floor.
    [Test]
    public void MoveNpcToPos_StandsAsASpawnThere_AndSendsTheControlThisTick() {
        StartSpawns(Spawn(101, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)));
        Action("""<action name="spawn_monster" spawn_ids="101" />""");
        FieldNpc npc = Field.EnumerateNpcs().Single();
        var cells = new List<(int, int, int)>();
        for (int x = -14; x <= 14; x++) {
            for (int y = -14; y <= 14; y++) {
                cells.Add((x, y, -1));
            }
        }
        Field.Navigation.Collision = new FieldCollision(cells, [], []);
        Vector3 target = new(600, 300, 40);
        Vector3 stand = Field.NpcStand(target);
        npc.Update(Field.FieldTick);
        npc.SendControl = false;

        Action("""<action name="move_npc_to_pos" pos="600,300,40" rot="0,0,45" spawn_id="101" />""");

        Vector3 agent = npc.Navigation!.GetAgentPosition();
        Assert.Multiple(() => {
            Assert.That(stand.Z, Is.EqualTo(40), "a flier over the floor keeps its height");
            Assert.That(npc.Position, Is.EqualTo(stand));
            Assert.That(npc.Origin, Is.EqualTo(stand));
            Assert.That(agent.X, Is.EqualTo(600).Within(1f));
            Assert.That(agent.Y, Is.EqualTo(300).Within(1f));
            Assert.That(npc.SendControl, Is.True);
        });
    }

    // arcade_spring_farm_spawn_monster (11, 51000001): the spawn points spawn and each is worth the score once.
    [Test]
    public void SpringFarmSpawnMonster_ScoreOfEachPoint() {
        StartSpawns(Spawn(1001, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)),
            Spawn(1002, new Vector3(-300, 0, 0), new SpawnPointNPCListEntry(MobId, 1)));

        Action("""<action name="arcade_spring_farm_start_game" type="StartGame" life_count="3" />""");
        Action("""<action name="arcade_spring_farm_spawn_monster" type="SpawnMonster" score="5000" spawn_ids="1001,1002" />""");
        Assert.That(Field.Mobs.Values.Select(npc => npc.SpawnPointId).Order(), Is.EqualTo(new[] { 1001, 1002 }));
        Assert.That((Field.SpringFarm!.SpawnCleared(1001), Field.SpringFarm.SpawnCleared(1002), Field.SpringFarm.Score), Is.EqualTo((true, true, 10000)));
    }

    // The boss gauge as 02000403_bf opens it (the siege fields: spawn_monster, then the gauge) and closes it:
    // shadow_expedition_open_boss_gauge (12 KR uses) sends board kind 1 with the title, 0 and the most points,
    // and counts the monsters alive now; each kill moves the gauge (command 1); shadow_expedition_close_boss_gauge
    // (19) closes the board (command 2) and stops the count.
    [Test]
    public void ShadowExpeditionBossGauge_OpenCountClose() {
        StartSpawns(Spawn(2002, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(MobId, 2)));
        // The test field skips the FieldManager ctor: its board lock is made here.
        typeof(FieldManager).GetField("scoreBoardLock", Any)!.SetValue(Field, new object());
        Action("""<action name="spawn_monster" spawn_ids="2002" auto_target="0" />""");
        test.TakeSent();

        Action("""<action name="shadow_expedition_open_boss_gauge" type="OpenBossGauge" title="$02000403_BF__EVENT_02__9$" max_gauge_point="1000" />""");
        ByteReader open = Sent(SendOp.ShadowExpedition).Single();
        Assert.That((open.ReadByte(), open.ReadByte(), open.ReadUnicodeString(), open.ReadInt(), open.ReadInt(), open.Available),
            Is.EqualTo(((byte) 0, (byte) 1, "$02000403_BF__EVENT_02__9$", 0, 1000, 0)));

        Field.ShadowGaugeKilled(Field.Mobs.Keys.First());
        ByteReader points = Sent(SendOp.ShadowExpedition).Single();
        Assert.That((points.ReadByte(), points.ReadInt()), Is.EqualTo(((byte) 1, 500)));

        Action("""<action name="shadow_expedition_close_boss_gauge" type="CloseBossGauge" />""");
        Assert.That(Sent(SendOp.ShadowExpedition).Select(reader => reader.ReadByte()), Is.EqualTo(new[] { (byte) 2 }));
        Assert.That((Field.ShadowGauge, Field.ScoreBoardOpen), Is.EqualTo(((ShadowGauge?) null, (ScoreBoard.Board?) null)));
    }

    // A spawn point that names an npc the ingest left out (its features are all off for the locale: in KR data
    // 02000420, 02000427, 02000499 and 52000187 name 23000076-7, 21001025-6, 29000404 and 11004206-7) spawns the
    // rest of its npcs and logs only at debug level; before, each such npc was an error line.
    [Test]
    public void SpawnMonster_NpcNotIngestedIsSkippedQuietly() {
        StartSpawns(Spawn(5, new Vector3(300, 0, 0), new SpawnPointNPCListEntry(29000404, 1), new SpawnPointNPCListEntry(MobId, 1)));
        // A miss asks the database: an empty one here.
        typeof(MetadataStorage<int, NpcMetadata>).GetField("Context", Any)!.SetValue(Field.NpcMetadata,
            new MetadataContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options));
        var log = new LogSink();
        typeof(TriggerContext).GetField("logger", Any)!.SetValue(context,
            new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger());

        Action("""<action name="spawn_monster" spawn_ids="5" auto_target="0" />""");

        Assert.That(Field.Mobs.Values.Select(npc => npc.Value.Metadata.Id), Is.EqualTo(new[] { MobId }));
        Assert.That(log.Events.Where(e => e.Level >= LogEventLevel.Warning), Is.Empty);
        Assert.That(log.Events.Where(e => e.Level == LogEventLevel.Debug && e.Properties.ContainsKey("NpcId")).Select(e => e.Properties["NpcId"].ToString()),
            Is.EqualTo(new[] { "29000404" }));
    }

    // add_balloon_talk on an event spawn point no create_monster has filled (KR data: 52000187 tutorial spawn 102,
    // 63000041 spawn 102 and 666, 84000006 spawn 201 and 102, 02020006 spawn 15401 and 15501 are event spawn points
    // no trigger of the map spawns) has no npc to talk: nothing is sent and the miss logs at debug level only.
    // Before, each was an error line. Chosen here: debug, as the balloon has no object id to go to.
    [Test]
    public void AddBalloonTalk_NoNpcAtTheSpawnIsQuiet() {
        StartSpawns();
        var log = new LogSink();
        typeof(TriggerContext).GetField("logger", Any)!.SetValue(context,
            new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger());
        test.TakeSent();

        Action("""<action name="add_balloon_talk" spawn_id="102" msg="$52000187_QD__TUTORIAL__0$" duration="3000" delay_tick="0" />""");

        Assert.That(Sent(SendOp.Cinematic), Is.Empty);
        Assert.That(log.Events.Where(e => e.Level >= LogEventLevel.Warning), Is.Empty);
    }

    // An npc of spawn 101 at the origin with the made-up npc's model playing these sequences (each 1 s with its end key), sent along the patrol
    // by move_npc and updated for ten seconds of field ticks.
    private FieldNpc WalkPatrol(NpcMetadata npc, string[] sequences, MS2PatrolData patrol, Action<FieldNpc>? onStep = null, int delay = 0) {
        StartSpawns(Spawn(101, Vector3.Zero, new SpawnPointNPCListEntry(npc.Id, 1)));
        NpcMetadataStorage table = NpcTable(npc);
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model",
            sequences.Select((name, i) => new AnimationSequenceMetadata(name, (short) i, 1f, [new AnimationKey("end", 1f)])).ToDictionary(sequence => sequence.Name)));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(table, animations);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, table);
        typeof(MapEntityMetadata).GetField("<Patrols>k__BackingField", Any)!.SetValue(Field.Entities, new List<MS2PatrolData> { patrol });

        Action($"""<action name="spawn_monster" spawn_ids="101" auto_target="0" delay="{delay}" />""");
        Action($"""<action name="move_npc" spawn_id="101" patrol_name="{patrol.Name}" />""");
        FieldNpc walker = Field.EnumerateNpcs().Single();
        long tick = Field.FieldTick;
        for (int step = 0; step < 100; step++) {
            tick += 100;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            Field.Scheduler.InvokeAll();
            walker.Update(tick);
            onStep?.Invoke(walker);
        }
        return walker;
    }

    // A leg after one flown off the navmesh starts where the npc is, not where its navmesh agent was left: a flight
    // does not move the agent, and the next leg's checks (cut off, off the mesh) and path started from the place of
    // the last walk. KR row: 02000422_bf's navy 11003553 (MS2PatrolData uuid a2db5e76) climbs to the deck in a straight
    // line, and its agent stayed on the lower floor by its spawn; from there waypoint 12's poly (on the lower floor
    // under the deck) was reachable, so the npc walked instead of flying and missed the waypoint by 155, every lap.
    // Here the npc flies off the flat mesh (2,000 across each way) to (2600, 0); before, the next leg was a path from
    // the agent at the spawn, which the npc at (2600, 0) never followed.
    [Test]
    public void MoveNpc_LegAfterAFlightStartsWhereTheNpcIs() {
        NpcMetadata mob = Npc(MobId, 0) with { Action = new NpcMetadataAction(0, 100, 200, [], 0, "") };
        var route = new MS2PatrolData("a2db5e76", "MS2PatrolData9", false, 5, false, [
            new MS2WayPoint("1", true, new Vector3(2600, 0, 0), Vector3.Zero, "Walk_A", "", 0, false),
            new MS2WayPoint("2", true, new Vector3(1500, 1000, 0), Vector3.Zero, "Walk_A", "", 0, false),
        ]);

        float nearestSpawn = float.MaxValue;
        bool flown = false;
        FieldNpc npc = WalkPatrol(mob, ["Idle_A", "Walk_A", "Run_A"], route, walker => {
            flown |= walker.Position.X > 2500;
            if (flown) {
                nearestSpawn = Math.Min(nearestSpawn, walker.Position.Length());
            }
        });
        Assert.That(Vector3.Distance(npc.Position, new Vector3(1500, 1000, 0)), Is.LessThan(10));
        Assert.That(nearestSpawn, Is.GreaterThan(1500)); // the straight leg from (2600, 0) passes 1,664 from the spawn
    }

    // A ground waypoint that lies beside the navmesh, past its edge but within the poly search box, is still reached:
    // the path stops at the edge, so the npc flies the rest (Chosen here, as for a waypoint off the mesh). KR rows:
    // 63000015_cs's MS2PatrolData_201, 204 and 206 end 80 units across the ground from the mesh, 52010018_qd's
    // MS2PatrolData_1007_B 449 and 52010055_qd's PatrolDataBalrog_Open_115 105; before, each npc stopped at the edge.
    [Test]
    public void MoveNpc_WaypointBesideTheMeshIsReached() {
        NpcMetadata mob = Npc(MobId, 0) with { Action = new NpcMetadataAction(0, 100, 200, [], 0, "") };
        var route = new MS2PatrolData("1d2e3f40", "MS2PatrolData_201", false, 5, false,
            [new MS2WayPoint("1", true, new Vector3(2150, 0, 0), Vector3.Zero, "Walk_A", "", 0, false)]);

        FieldNpc npc = WalkPatrol(mob, ["Idle_A", "Walk_A", "Run_A"], route);
        Assert.That(Vector3.Distance(npc.Position, new Vector3(2150, 0, 0)), Is.LessThan(10));
    }

    // An npc whose model gives no walk or run speed (npcdata reads them from the model's walkSpeed/runSpeed and
    // keeps 0 without them, npcdata.cpp:654, 1526; 0 and 0 is a stationary npc, npcdata.cpp:798) still walks a
    // patrol that has a speed, at that speed: 02000026_in main sends Anos (11003313, model 02010044_Anos with
    // Walk_A, no speeds) along MS2PatrolData_Anos_00 (speed 2, one waypoint 450 units off). Before, its speed was
    // 2 x 0 and it stood in Walk where it spawned.
    [Test]
    public void MoveNpc_PatrolSpeedMovesAnNpcWithoutSpeeds() {
        NpcMetadata anos = Npc(FriendId, 1) with { Action = new NpcMetadataAction(0, 0, 0, [], 0, "") };
        var patrol = new MS2PatrolData("56fd6997", "MS2PatrolData_Anos_00", false, 2, false,
            [new MS2WayPoint("48f49404", true, new Vector3(-450, 0, 0), Vector3.Zero, "", "", 0, false)]);

        FieldNpc npc = WalkPatrol(anos, ["Idle_A", "Walk_A", "Run_A"], patrol);
        Assert.That(Vector3.Distance(npc.Position, new Vector3(-450, 0, 0)), Is.LessThan(30));
    }

    // A trigger's order runs during a spawn_monster delay: the original server's 52000069 npc (delay 4000) walks at 3.1 s
    // on its script's move. Here the npc of delay 30000 walks the patrol in its first 10 s, still held.
    [Test]
    public void SpawnMonster_DelayLetsOrdersRun() {
        NpcMetadata mob = Npc(MobId, 0) with { Action = new NpcMetadataAction(0, 100, 200, [], 0, "") };
        var patrol = new MS2PatrolData("uuid", "MS2PatrolData_2000", false, 2, false,
            [new MS2WayPoint("w1", true, new Vector3(-450, 0, 0), Vector3.Zero, "", "", 0, false)]);

        FieldNpc npc = WalkPatrol(mob, ["Idle_A", "Walk_A", "Run_A"], patrol, delay: 30000);
        Assert.That(npc.AiHoldUntilTick, Is.GreaterThan(Field.FieldTick));
        Assert.That(Vector3.Distance(npc.Position, new Vector3(-450, 0, 0)), Is.LessThan(30));
    }

    // A script path that ends in the hold plays its end's arrive animation on arrival, as without a delay: the arrive
    // animation is the routine after the last leg, which the path no longer covers. Here the npc of delay 30000 reaches
    // the waypoint in 10 s and plays Bore_A there, still held; an npc without a delay plays it too.
    [TestCase(0)]
    [TestCase(30000)]
    public void SpawnMonster_DelayPathEndPlaysItsArrive(int delay) {
        NpcMetadata mob = Npc(MobId, 0) with { Action = new NpcMetadataAction(0, 100, 200, [], 0, "") };
        var patrol = new MS2PatrolData("uuid", "MS2PatrolData_2000", false, 2, false,
            [new MS2WayPoint("w1", true, new Vector3(-450, 0, 0), Vector3.Zero, "", "Bore_A", 2000, false)]);

        bool played = false;
        FieldNpc npc = WalkPatrol(mob, ["Idle_A", "Walk_A", "Run_A", "Bore_A"], patrol,
            walker => played |= (typeof(FieldNpc).GetField("idleTask", Any)!.GetValue(walker) as MovementState.NpcEmoteTask)?.Sequence == "Bore_A",
            delay);
        Assert.Multiple(() => {
            Assert.That(played, Is.True, "Bore_A played at the waypoint");
            Assert.That(typeof(FieldNpc).GetField("arriveAtEnd", Any)!.GetValue(npc), Is.Null);
            Assert.That(npc.AiHoldUntilTick > Field.FieldTick, Is.EqualTo(delay > 0));
        });
    }

    // A patrol npc whose model has no Walk_A walks with the next sequence it has (Run_A, then Idle_A); on an air
    // waypoint with no ApproachAnimation one without Fly_A flies with Walk_A or Run_A. Chosen here: the client
    // plays the sequence NpcControl names, so any sequence moves it; before, the npc stayed with a "No walk sequence
    // found" warning. KR rows: 52000116_qd idle sends Nelf (11003163, model 11000492_Nelf: Idle_A, Talk_A, no
    // Walk_A or Run_A) along MS2PatrolData_3001 (speed 2, 75 units); 52020036_qd's WavePatrolData air waypoints
    // (ApproachAnimation "") carry 29000371 (Walk_A, Run_A, no Fly_A; walk 200, run 400).
    [Test]
    public void MoveNpc_PatrolWithoutWalkOrFlySequence() {
        var nelfRoute = new MS2PatrolData("ccd3fdca", "MS2PatrolData_3001", false, 2, false,
            [new MS2WayPoint("34d8bb4f", true, new Vector3(-75, 0, 0), Vector3.Zero, "", "", 0, false)]);
        NpcMetadata nelf = Npc(FriendId, 1) with { Action = new NpcMetadataAction(0, 120, 320, [], 0, "") };
        Assert.That(Vector3.Distance(WalkPatrol(nelf, ["Idle_A", "Talk_A"], nelfRoute).Position, new Vector3(-75, 0, 0)), Is.LessThan(30));

        var waveRoute = new MS2PatrolData("002cc854", "WavePatrolDataEast", true, 2, false,
            [new MS2WayPoint("w1", true, new Vector3(600, 0, 0), Vector3.Zero, "", "", 0, true)]);
        NpcMetadata bat = Npc(MobId, 0) with { Action = new NpcMetadataAction(0, 200, 400, [], 0, "") };
        Assert.That(Vector3.Distance(WalkPatrol(bat, ["Idle_A", "Walk_A", "Run_A"], waveRoute).Position, new Vector3(600, 0, 0)), Is.LessThan(30));
    }

    // A path a trigger's MoveNpc gives that is not a loop ends at its last waypoint, and the npc's idle walks
    // (Walk_A routine within moveArea) start from there, not from its spawn. Chosen here: a trigger moves an npc to
    // a place to keep it there (wave mobs into the fight, an npc to the spot of its next talk); before, the npc
    // walked back toward its spawn once it arrived. KR row: 02000086_bf 03_wave sends 21000086 (Walk_A 5000 of
    // 10000, moveArea 150, walk 50) along MS2PatrolData_601, 450 units, and it ended about 100 units back.
    [Test]
    public void MoveNpc_IdleWalkStaysAtThePathEnd() {
        NpcMetadata mob = Npc(MobId, 0) with { Action = new NpcMetadataAction(720, 50, 200, [new NpcAction("Walk_A", 100)], 150, "") };
        mob = mob with { Stat = mob.Stat with { Stats = new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 } } };
        var route = new MS2PatrolData("8e1a0c11", "MS2PatrolData_601", false, 2, false,
            [new MS2WayPoint("356aacd3", true, new Vector3(-600, 0, 0), Vector3.Zero, "", "", 0, false)]);

        FieldNpc npc = WalkPatrol(mob, ["Idle_A", "Walk_A", "Run_A"], route);
        Assert.That(Vector3.Distance(npc.Position, new Vector3(-600, 0, 0)), Is.LessThan(200));
    }

    // A patrol leg run with Run_A by an npc that has a walk speed but no run speed, on a patrol without a speed,
    // goes at the walk speed. Chosen here: 645 KR npcs have no runSpeed; 52000068_qd tria_seige_movie sends the
    // guard 11001667 (walk 120, no run) along MS2PatrolData_soldier (ApproachAnimation Run_A, no speed, about
    // 1,490 units), and it stood where it spawned.
    [Test]
    public void MoveNpc_RunLegWithoutRunSpeedTakesTheWalkSpeed() {
        NpcMetadata guard = Npc(FriendId, 1) with { Action = new NpcMetadataAction(0, 120, 0, [], 0, "") };
        var route = new MS2PatrolData("f3ba88bf", "MS2PatrolData_soldier", false, 0, false,
            [new MS2WayPoint("4ba11dc0", true, new Vector3(-450, 0, 0), Vector3.Zero, "Run_A", "", 0, false)]);

        FieldNpc npc = WalkPatrol(guard, ["Idle_A", "Walk_A", "Run_A"], route);
        Assert.That(Vector3.Distance(npc.Position, new Vector3(-450, 0, 0)), Is.LessThan(30));
    }

    private sealed class LogSink : ILogEventSink {
        public readonly List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
