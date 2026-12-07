using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Caching;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Util;
using static Maple2.Model.Metadata.AiMetadata;

namespace Maple2.Server.Tests.Game;

// Mobs that chase one target spread around it (ChaseSlot) instead of standing in one heap where their paths enter
// its reach: on the original server battle mobs near one player stand 27u apart at p10 (KMS2), ours stood 3u apart.
public class MobChaseSpacingTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string AiPath = "AI_StateTest.xml";
    private const int NpcId = 21000001;
    private const int Till = 150;
    private static readonly string[] Sequences = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];

    private readonly List<FieldNpc> mobs = [];

    private void StartField(float capsuleRadius = 10, int till = Till) {
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, TriggerHallGameTests.FlatNavigation());
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int, IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.NpcTable(Sequences, AiStateTests.Npc(NpcId) with {
                Stat = new NpcMetadataStat(new Dictionary<BasicAttribute, long> { [BasicAttribute.Health] = 100, [BasicAttribute.MovementSpeed] = 100 }, [], [], [], []),
                Property = new NpcMetadataProperty([], new NpcMetadataCapsule(capsuleRadius, 100), null),
            }));
        // Each sequence loops at 1 s, as a model's does: without an end key a walk ends on its first update.
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        animations.AddReplace("test_model", new AnimationMetadata("test_model", Sequences.Select((name, i) =>
            new AnimationSequenceMetadata(name, (short) (i + 1), 5, [new AnimationKey("end", 1f)])).ToDictionary(sequence => sequence.Name)));
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(Field.NpcMetadata, animations);
        Entry[] battle = [new TraceNode("trace", [], 4000, 0, "", 0, till, 0, 0, false)];
        typeof(FieldManager).GetField("<AiMetadata>k__BackingField", Any)!.SetValue(Field,
            AiStateTests.AiTable(new AiMetadata(AiPath, [], battle, [], [], false, "", ""), new AiMetadata(Constant.PetFieldAiPath, [], [], [], [])));
        SetTick(1_000_000);
    }

    private void SetTick(long tick) => typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);

    // count mobs spawned in a heap around the point, all fighting the test player at the target.
    private void SpawnHeap(int count, Vector3 heap, Vector3 target, float capsuleRadius = 10, int till = Till) {
        mobs.Clear();
        StartField(capsuleRadius, till);
        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        test.Session.Player.Position = target;
        for (int i = 0; i < count; i++) {
            FieldNpc npc = Field.SpawnNpc(metadata!, heap + new Vector3(0, 3 * i, 0), Vector3.Zero)!;
            npc.BattleState.ForceTarget(test.Session.Player);
            mobs.Add(npc);
        }
        test.TakeSent();
    }

    private void Run(int updates) {
        for (int i = 0; i < updates; i++) {
            SetTick(Field.FieldTick + 100);
            foreach (FieldNpc npc in mobs) {
                npc.Update(Field.FieldTick);
            }
        }
    }

    private FieldNpc Stander(Vector3 position) {
        Assert.That(Field.NpcMetadata.TryGet(NpcId, out NpcMetadata? metadata), Is.True);
        return Field.SpawnNpc(metadata!, position, Vector3.Zero, disableAi: true)!;
    }

    private static Vector3? ChaseSlotOf(FieldNpc npc) =>
        (Vector3?) typeof(MovementState).GetField("chaseSlot", Any)!.GetValue(npc.MovementState);

    private static float Flat(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    private List<float> NearestNeighbours() =>
        mobs.Select(npc => mobs.Where(other => other != npc).Min(other => Flat(npc.Position, other.Position))).ToList();

    [Test]
    public void AHeapOfChasers_SpreadsAroundItsTarget() {
        SpawnHeap(8, new Vector3(1000, 0, 0), Vector3.Zero);

        Run(200);

        Assert.That(test.Errors, Is.Empty);
        Assert.Multiple(() => {
            Assert.That(mobs.Select(npc => Flat(npc.Position, Vector3.Zero)), Has.All.LessThanOrEqualTo(Till + 10f), "every mob is in reach");
            Assert.That(NearestNeighbours(), Has.All.GreaterThanOrEqualTo(ChaseSlot.MinSpacing - 5), "no two mobs in one heap");
        });
    }

    // Once in reach the mobs stand: no slot swapping or creeping while the target stands still.
    [Test]
    public void SpreadChasers_StandStillAroundAStillTarget() {
        SpawnHeap(8, new Vector3(1000, 0, 0), Vector3.Zero);
        Run(200);
        List<Vector3> settled = mobs.Select(npc => npc.Position).ToList();

        Run(50);

        Assert.That(mobs.Select(npc => npc.Position), Is.EqualTo(settled));
    }

    // When the target walks off, the pack follows and spreads around it again.
    [Test]
    public void SpreadChasers_FollowAMovingTargetAndSpreadAgain() {
        SpawnHeap(8, new Vector3(1000, 0, 0), Vector3.Zero);
        Run(200);

        test.Session.Player.Position = new Vector3(-800, 400, 0);
        Run(250);

        Assert.That(test.Errors, Is.Empty);
        Assert.Multiple(() => {
            Assert.That(mobs.Select(npc => Flat(npc.Position, test.Session.Player.Position)), Has.All.LessThanOrEqualTo(Till + 10f));
            Assert.That(NearestNeighbours(), Has.All.GreaterThanOrEqualTo(ChaseSlot.MinSpacing - 5));
        });
    }

    // Mobs as wide as their reach allows only a few around the target (capsule radius 50, reach 100: a ring of 80 holds
    // four slots 100 apart) still spread: the ring is kept down to half a spacing in radius, not a whole one.
    [Test]
    public void WideMobsWithAShortReach_StillSpread() {
        SpawnHeap(3, new Vector3(1000, 0, 0), Vector3.Zero, capsuleRadius: 50, till: 100);

        Run(200);

        Assert.That(test.Errors, Is.Empty);
        Assert.Multiple(() => {
            Assert.That(mobs.Select(npc => Flat(npc.Position, Vector3.Zero)), Has.All.LessThanOrEqualTo(110f), "every mob is in reach");
            Assert.That(NearestNeighbours(), Has.All.GreaterThanOrEqualTo(95f), "a body width (2 x 50) apart");
        });
    }

    // A chase whose path to its slot ends short of the slot (as a navmesh path can) but in reach of the target ends
    // there, and holds its stop for one battle period as a chase that ends in reach does: a run within the period
    // sends no stop. Here each chaser's slot is moved 30 in toward the target as it comes to it, so its path ends
    // 30 from the slot it heads for. A block goes out on every update, so every chase end may take a hold.
    [Test]
    public void AChaseEndedShortOfItsSlot_HoldsTheStop() {
        SpawnHeap(8, new Vector3(1000, 0, 0), Vector3.Zero);
        FieldInfo slotField = typeof(MovementState).GetField("chaseSlot", Any)!;
        FieldInfo heldUntil = typeof(MovementState).GetField("stopHeldUntil", Any)!;

        var moved = new HashSet<FieldNpc>();
        int ends = 0, held = 0;
        for (int i = 0; i < 200; i++) {
            SetTick(Field.FieldTick + 100);
            foreach (FieldNpc npc in mobs) {
                bool walking = npc.MovementState.State == ActorState.Walk;
                if (walking && !moved.Contains(npc) && ChaseSlotOf(npc) is { } slot && Flat(npc.Position, slot) < 40) {
                    slotField.SetValue(npc.MovementState, (Vector3?) (slot - 30 * Vector3.Normalize(slot with { Z = 0 })));
                    moved.Add(npc);
                }
                npc.MovementState.ControlSent();
                npc.Update(Field.FieldTick);
                if (walking && moved.Contains(npc) && npc.MovementState.State != ActorState.Walk) {
                    ends++;
                    if ((long) heldUntil.GetValue(npc.MovementState)! > Field.FieldTick) {
                        held++;
                    }
                }
            }
        }

        Assert.That(test.Errors, Is.Empty);
        Assert.That(ends, Is.GreaterThan(0), "chases end short of their slots");
        Assert.That(held, Is.EqualTo(ends), "every such chase end holds the stop");
    }

    // A walk to a target out of battle (here a mob that cannot fight, walked to the player) takes no slot: it ends
    // where it enters the reach, as before, not on the ring 0.8 of the reach in.
    [Test]
    public void AWalkToATargetOutOfBattle_TakesNoSlot() {
        SpawnHeap(4, new Vector3(1000, 0, 0), Vector3.Zero);
        Run(200);
        FieldNpc walker = Stander(new Vector3(-1000, 0, 0));
        // No AI (it would wander off at once) and no fight.
        walker.AiOff = true;
        walker.BattleState.CanBattle = false;
        Assert.That(walker.BattleState.InBattle, Is.False);

        walker.MovementState.TryMoveTargetDistance(test.Session.Player, Till, isBattle: false, "Walk_A");
        for (int i = 0; i < 150; i++) {
            SetTick(Field.FieldTick + 100);
            walker.Update(Field.FieldTick);
        }

        Assert.Multiple(() => {
            Assert.That(walker.BattleState.InBattle, Is.False);
            Assert.That(Flat(walker.Position, Vector3.Zero), Is.InRange(Till - 15f, Till + 1f), "stops where it enters the reach");
        });
    }

    // A pet takes no slot either (a summoned pet follows its owner through these walks): where the mobs around its owner
    // leave a free slot, the pet's goal is still the owner's own point.
    [Test]
    public void APet_TakesNoSlot() {
        SpawnHeap(4, new Vector3(1000, 0, 0), Vector3.Zero);
        Run(200);
        test.RegisterPet(NpcId, type: 2);
        ItemMetadata metadata = TestGameSession.Metadata(NpcId, type: 11, slotMax: 1);
        var item = new Item(metadata with { Property = metadata.Property with { PetId = NpcId } });
        FieldPet pet = Field.SpawnPet(item, new Vector3(-1000, 0, 0), Vector3.Zero, player: test.Session.Player)!;
        MethodInfo goal = typeof(MovementState).GetMethod("ChaseGoal", Any)!;
        FieldNpc mobWalker = Stander(new Vector3(-1000, 0, 0));
        mobWalker.BattleState.ForceTarget(test.Session.Player);

        Assert.Multiple(() => {
            Assert.That(goal.Invoke(mobWalker.MovementState, [test.Session.Player, (float) Till]), Is.Not.Null, "a mob in battle there gets a slot");
            Assert.That(goal.Invoke(pet.MovementState, [test.Session.Player, (float) Till]), Is.Null);
        });
    }

    // A chaser on its way to its slot whose target jumps away (the slot is now out of the reach), while the chaser
    // is still within the reach of the target's new point: it drops the old slot (here it is in reach, so it stops),
    // it does not walk on to the old slot away from the target.
    [Test]
    public void TheTargetJumpsAway_TheChaserLeavesItsOldSlot() {
        SpawnHeap(1, new Vector3(400, 0, 0), Vector3.Zero);
        Stander(new Vector3(150, 0, 0));
        FieldNpc chaser = mobs[0];
        for (int i = 0; i < 100 && chaser.Position.X > 210; i++) {
            Run(1);
        }
        Assert.That(ChaseSlotOf(chaser), Is.Not.Null, "it walks to a slot beside the one standing in its way");
        Vector3 jumped = chaser.Position + new Vector3(50, -140, 0);
        test.Session.Player.Position = jumped;
        float before = Flat(chaser.Position, jumped);

        Run(5);

        Assert.That(test.Errors, Is.Empty);
        Assert.That(Flat(chaser.Position, jumped), Is.LessThanOrEqualTo(before + 0.01f), "it does not walk on away from the target");
        Assert.That(ChaseSlotOf(chaser) is not { } slot || Flat(slot, jumped) <= Till, Is.True, "no slot out of the new reach");
    }

    // A target at the navmesh's edge (x 2000): no slot is taken past the edge, every mob ends on the mesh.
    [Test]
    public void ATargetAtTheEdge_KeepsEveryMobOnTheMesh() {
        SpawnHeap(8, new Vector3(1000, 0, 0), new Vector3(1960, 0, 0));

        Run(200);

        Assert.That(test.Errors, Is.Empty);
        Assert.Multiple(() => {
            Assert.That(mobs.Select(npc => npc.Position.X), Has.All.LessThanOrEqualTo(2000f));
            Assert.That(mobs.Select(npc => Flat(npc.Position, test.Session.Player.Position)), Has.All.LessThanOrEqualTo(Till + 10f));
        });
    }
}

// The slot pick on its own: the free angle nearest the side the mob comes from, never past a wall or a ledge (the
// straight move from the target stops short of it) and never out of reach above or below.
public class ChaseSlotTests {
    private static readonly ChaseSlot.Occupant[] OneOnTheRight = [new(new Vector2(120, 0), 25)];

    private static Vector3? Open(Vector3 from, Vector3 to) => to;

    [Test]
    public void NoOneElseNear_NoSlot() {
        Assert.That(ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 0, 0), 25, 150, [], Open), Is.Null);
    }

    [Test]
    public void TheFreeAngleNearestTheMob_IsTaken() {
        Vector3? slot = ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 0, 0), 25, 150, OneOnTheRight, Open);

        Assert.That(slot, Is.Not.Null);
        Assert.That(Vector2.Distance(new Vector2(slot!.Value.X, slot.Value.Y), new Vector2(120, 0)), Is.GreaterThanOrEqualTo(50f));
        Assert.That(slot.Value.X, Is.GreaterThan(80f), "still on the mob's side");
        Assert.That(new Vector2(slot.Value.X, slot.Value.Y).Length(), Is.EqualTo(120f).Within(0.01f));
    }

    // A wall on the side y > 0 cuts every straight move there in half: the slot is on the other side.
    [Test]
    public void ASlotBehindAWall_IsPassedOver() {
        static Vector3? Wall(Vector3 from, Vector3 to) => to.Y > 1 ? Vector3.Lerp(from, to, 0.5f) : to;

        Vector3? slot = ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 50, 0), 25, 150, OneOnTheRight, Wall);

        Assert.That(slot, Is.Not.Null);
        Assert.That(slot!.Value.Y, Is.LessThanOrEqualTo(1f));
    }

    // A mob as wide as its reach allows (radius 50, reach 100, ring 80): two slots fit 100 apart on the ring, so it
    // gets one beside the mob in its way.
    [Test]
    public void AWideMobWithAShortReach_StillGetsASlot() {
        Vector3? slot = ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 0, 0), 50, 100, [new ChaseSlot.Occupant(new Vector2(80, 0), 50)], Open);

        Assert.That(slot, Is.Not.Null);
        Assert.That(Vector2.Distance(new Vector2(slot!.Value.X, slot.Value.Y), new Vector2(80, 0)), Is.GreaterThanOrEqualTo(100f));
        Assert.That(new Vector2(slot.Value.X, slot.Value.Y).Length(), Is.EqualTo(80f).Within(0.01f));
    }

    // A slot the wall or ledge pulls in next to another mob is passed over: the move from the target to the free point
    // (104, 60) stops 25 short at (104, 35), 38 from the mob at (120, 0), inside both bodies (50).
    [Test]
    public void ASlotPulledInNextToAMob_IsPassedOver() {
        static Vector3? Pull(Vector3 from, Vector3 to) => to.Y > 30 ? to with { Y = to.Y - 25 } : to;

        Vector3? slot = ChaseSlot.Find(Vector3.Zero, new Vector3(866, 500, 0), 25, 150, OneOnTheRight, Pull);

        Assert.That(slot, Is.Not.Null);
        Assert.That(Vector2.Distance(new Vector2(slot!.Value.X, slot.Value.Y), new Vector2(120, 0)), Is.GreaterThanOrEqualTo(50f));
    }

    // Off the mesh everywhere, or every floor too far below the target: no slot, the mob walks to the target.
    [Test]
    public void NoSlotOnTheMeshOrInReach_WalksToTheTarget() {
        Assert.Multiple(() => {
            Assert.That(ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 0, 0), 25, 150, OneOnTheRight, (_, _) => null), Is.Null);
            Assert.That(ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 0, 0), 25, 150, OneOnTheRight, (_, to) => to with { Z = -120 }), Is.Null);
            Assert.That(ChaseSlot.Find(Vector3.Zero, new Vector3(1000, 0, 0), 25, 30, OneOnTheRight, Open), Is.Null, "no ring fits in a 30 reach");
        });
    }
}
