using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using Caching;
using DotRecast.Core.Numerics;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;

namespace Maple2.Server.Tests.Game;

// A gate that closes a passage (GitHub issue #192, the Cusp of Life): no npc walks through it while it lives, a
// monster whose target is beyond it hits it, and once it breaks the way is open.
public class PassageGateTests : TriggerTestBase {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const int GateId = 24000215;
    private const int MobId = 21001015;
    private const int GuardId = 11003000;

    private static readonly NpcMetadataDistance Sight = new(0, 2000, 1000, 1000, 2000, 1000, 1000);

    private static NpcMetadata Gate() {
        NpcMetadata npc = TriggerNpcSpawnTests.Npc(GateId, 1);
        return npc with {
            Model = new NpcMetadataModel("Dummy", 1, 1),
            Basic = npc.Basic with { AttackGroup = 2, DefenseGroup = 1, PropertyTags = ["big_hp_bar", "always_display_hp_bar"] },
            Property = new NpcMetadataProperty([], new NpcMetadataCapsule(75, 150), new NpcMetadataCollision(new Vector3(150, 150, 150), Vector3.Zero)),
        };
    }

    private static NpcMetadata Mob() {
        NpcMetadata npc = TriggerNpcSpawnTests.Npc(MobId, 0);
        return npc with {
            Basic = npc.Basic with { AttackGroup = 1, DefenseGroup = 1 },
            Distance = Sight,
        };
    }

    private static NpcMetadata Guard() {
        NpcMetadata npc = TriggerNpcSpawnTests.Npc(GuardId, 1);
        return npc with { Basic = npc.Basic with { AttackGroup = 1, DefenseGroup = 1 }, Distance = Sight };
    }

    // A block floor (top 900) over the test area and the gate's two pillars, from x 375 to 450 each side of x 0, y -75
    // to 75: a passage 750 wide. With <paramref name="outerPillarsAtY"/>, a second pair of pillars further along the
    // same corridor (two gates in a line, as each Cusp lane has).
    private void StartField(float? outerPillarsAtY = null) {
        List<FieldCollision.Box> boxes = [
            FieldCollisionTests.Box(new Vector3(-450, -75, 900), new Vector3(-375, 75, 1300)),
            FieldCollisionTests.Box(new Vector3(375, -75, 900), new Vector3(450, 75, 1300)),
        ];
        if (outerPillarsAtY is float y) {
            boxes.Add(FieldCollisionTests.Box(new Vector3(-450, y - 75, 900), new Vector3(-375, y + 75, 1300)));
            boxes.Add(FieldCollisionTests.Box(new Vector3(375, y - 75, 900), new Vector3(450, y + 75, 1300)));
        }
        Navigation navigation = NpcGroundTests.WithCollision(NpcGroundTests.FloorAt(9.05f), NpcGroundTests.Cells(-14, 14, -14, 14, 5), [.. boxes]);
        Start();
        typeof(FieldManager).GetField("<Navigation>k__BackingField", Any)!.SetValue(Field, navigation);
        typeof(Actor<Player>).GetField("<Field>k__BackingField", Any)!.SetValue(test.Session.Player, Field);
        typeof(FieldManager).GetField("<Mobs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Npcs>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldNpc>());
        typeof(FieldManager).GetField("<Pets>k__BackingField", Any)!.SetValue(Field, new ConcurrentDictionary<int, FieldPet>());
        typeof(FieldManager).GetField("fieldBreakables", Any)!.SetValue(Field, new ConcurrentDictionary<string, FieldBreakable>());
        typeof(FieldManager).GetField(nameof(FieldManager.NpcEffects), Any)!.SetValue(Field,
            new ConcurrentDictionary<int, (string NifPath, bool IsOutline, float Scale, float RotateZ)>());
        typeof(FieldManager).GetField("<FieldInstance>k__BackingField", Any)!.SetValue(Field,
            new InstanceFieldMetadata(0, InstanceType.none, 0, false, 0, true, 0, 0, 0, 0));
        test.Register(TestGameSession.Metadata(30000071), TestGameSession.Metadata(50300014), TestGameSession.Metadata(30000084));
        test.SetServerTable(new NpcStatFactorTable(new Dictionary<int,
            IReadOnlyDictionary<int, IReadOnlyDictionary<int, NpcStatFactorMetadata>>>()));
        NpcMetadataStorage table = TriggerNpcSpawnTests.NpcTable(Gate(), Mob(), Guard());
        var animations = new LRUCache<string, AnimationMetadata>(10, 1);
        foreach (string model in (string[]) ["test_model", "Dummy"]) {
            animations.AddReplace(model, new AnimationMetadata(model, new Dictionary<string, AnimationSequenceMetadata>()));
        }
        typeof(NpcMetadataStorage).GetField("AniCache", Any)!.SetValue(table, animations);
        typeof(FieldManager).GetField("<NpcMetadata>k__BackingField", Any)!.SetValue(Field, table);
        test.TakeSent();
    }

    private FieldNpc Spawn(NpcMetadata metadata, Vector3 position, float rotationZ = 0) {
        FieldNpc? npc = Field.SpawnNpc(metadata, position, new Vector3(0, 0, rotationZ));
        Assert.That(npc, Is.Not.Null);
        return npc!;
    }

    private static void Kill(FieldNpc npc) {
        typeof(FieldNpc).GetProperty(nameof(FieldNpc.IsDead))!.GetSetMethod(true)!.Invoke(npc, [true]);
        Assert.That(npc.IsDead, Is.True);
    }

    // Walks the npc along its path to the goal as its walk does (the end of each segment), and gives the lowest y it
    // came to.
    private static float WalkTo(FieldNpc npc, Vector3 goal) {
        Assert.That(npc.Navigation!.PathTo(goal), Is.True);
        float lowest = npc.Position.Y;
        for (int i = 0; i < 40; i++) {
            (Vector3 _, Vector3 end) = npc.Navigation.Advance(TimeSpan.FromSeconds(0.15), 400, out bool following);
            if (!following || end == npc.Position) {
                break;
            }
            npc.Position = end;
            lowest = MathF.Min(lowest, end.Y);
        }
        return lowest;
    }

    // A monster walking down the corridor stops StandOff short of the living gate's wall; once the gate breaks it
    // walks through. It walked through the closed gate before (the issue).
    [Test]
    public void AWalkThroughALivingGate_StopsAtTheWall_ThenGoesOnOnceItBreaks() {
        StartField();
        FieldNpc gate = Spawn(Gate(), new Vector3(0, 0, 899), 180);
        Assert.That(Field.PassageGates, Has.Length.EqualTo(1));
        FieldNpc mob = Spawn(Mob(), new Vector3(0, 500, 899));

        float held = WalkTo(mob, new Vector3(0, -500, 899));
        Assert.That(held, Is.EqualTo(50).Within(1));

        Kill(gate);
        float passed = WalkTo(mob, new Vector3(0, -500, 899));
        Assert.That(passed, Is.LessThan(-400));
    }

    // A dash or a push (a straight move over the navmesh) through the living gate ends StandOff short of its wall, as a
    // walk does; once the gate breaks it goes its whole way. Before, a monster's dash took it past the gate.
    [Test]
    public void ADashThroughALivingGate_StopsAtTheWall_ThenGoesOnOnceItBreaks() {
        StartField();
        FieldNpc gate = Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc mob = Spawn(Mob(), new Vector3(0, 300, 899));

        Assert.That(mob.Navigation!.MoveStraight(new Vector3(0, -300, 899)), Is.True);
        Assert.That(mob.Position.Y, Is.EqualTo(50).Within(1));
        Assert.That(mob.Navigation.MoveStraight(new Vector3(0, -300, 899)), Is.False);
        Assert.That(mob.Position.Y, Is.EqualTo(50).Within(1));

        Kill(gate);
        Assert.That(mob.Navigation.MoveStraight(new Vector3(0, -300, 899)), Is.True);
        Assert.That(mob.Position.Y, Is.EqualTo(-300).Within(1));
    }

    // A battle npc behind the gate waits at it: the gate holds its walk as it holds the monsters'.
    [Test]
    public void ABattleNpcBehindTheGate_WaitsAtTheWall() {
        StartField();
        Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc guard = Spawn(Guard(), new Vector3(0, -500, 899));

        WalkTo(guard, new Vector3(0, 500, 899));
        Assert.That(guard.Position.Y, Is.EqualTo(-50).Within(1));
    }

    // A monster whose target is beyond the living gate takes the gate as its target; a battle npc (the gate's own
    // side) does not.
    [Test]
    public void AMonsterWhoseTargetIsBeyondTheGate_HitsTheGate() {
        StartField();
        FieldNpc gate = Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc mob = Spawn(Mob(), new Vector3(0, 300, 899));
        FieldNpc guard = Spawn(Guard(), new Vector3(0, -300, 899));

        mob.BattleState.ForceTarget(guard);
        mob.BattleState.Update(Field.FieldTick);
        Assert.That(mob.BattleState.Target, Is.SameAs(gate));

        guard.BattleState.ForceTarget(mob);
        guard.BattleState.Update(Field.FieldTick);
        Assert.That(guard.BattleState.Target, Is.SameAs(mob));
    }

    // A friendly Dummy with a bar in the open (no solid on both sides) is a guarded object, not a gate: no wall.
    [Test]
    public void AGuardedObjectInTheOpen_ClosesNothing() {
        StartField();
        Spawn(Gate(), new Vector3(0, 1000, 899), 180);

        Assert.That(Field.PassageGates, Is.Empty);
    }

    // Of two gates in a line, a monster outside both whose target is beyond them hits the outer gate, the one its way
    // crosses first, whatever order the gates were spawned in. Before, it took the first gate spawned (the inner one)
    // and set off towards it.
    [Test]
    public void AMonsterOutsideTwoGatesInALine_HitsTheNearerGate() {
        StartField(outerPillarsAtY: 400);
        Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc outer = Spawn(Gate(), new Vector3(0, 400, 899), 180);
        Assert.That(Field.PassageGates, Has.Length.EqualTo(2));
        FieldNpc mob = Spawn(Mob(), new Vector3(0, 600, 899));
        FieldNpc guard = Spawn(Guard(), new Vector3(0, -300, 899));

        mob.BattleState.ForceTarget(guard);
        mob.BattleState.Update(Field.FieldTick);
        Assert.That(mob.BattleState.Target, Is.SameAs(outer));
    }

    // A gate taken away (its corpse removed, a trigger's DestroyMonster) takes its wall with it; a gate spawned at the
    // same spot before the old one was removed (a repaired gate) keeps its own wall; a monster taken away takes none.
    [Test]
    public void ARemovedGate_TakesOnlyItsOwnWall() {
        StartField();
        FieldNpc old = Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc repaired = Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc mob = Spawn(Mob(), new Vector3(0, 500, 899));
        Assert.That(Field.PassageGates, Has.Length.EqualTo(2));

        RemoveNow(mob);
        Assert.That(Field.PassageGates, Has.Length.EqualTo(2));
        RemoveNow(old);
        Assert.That(Field.PassageGates, Has.Length.EqualTo(1));
        Assert.That(Field.PassageGates[0].Gate, Is.SameAs(repaired));
        RemoveNow(repaired);
        Assert.That(Field.PassageGates, Is.Empty);
    }

    // The removal RemoveNpc schedules, run now (the test field runs no scheduler).
    private void RemoveNow(FieldNpc npc) {
        typeof(FieldManager).GetMethod("RemoveNpcNow", Any)!.Invoke(Field, [npc.ObjectId]);
        Assert.That(Field.Npcs.ContainsKey(npc.ObjectId) || Field.Mobs.ContainsKey(npc.ObjectId), Is.False);
    }

    // A 1-block step jump of a path over the living gate's wall is refused (the walk stops at the takeoff); once the
    // gate breaks it is taken.
    [Test]
    public void AStepJumpOverALivingGate_IsRefused_ThenTakenOnceItBreaks() {
        StartField();
        FieldNpc gate = Spawn(Gate(), new Vector3(0, 0, 899), 180);
        FieldNpc mob = Spawn(Mob(), new Vector3(0, 100, 899));
        AgentNavigation navigation = mob.Navigation!;
        navigation.currentPath = [Field.Navigation.MeshPoint(new Vector3(0, 100, 899)), Field.Navigation.MeshPoint(new Vector3(0, -100, 899))];
        typeof(AgentNavigation).GetField("jumpIndices", Any)!.SetValue(navigation, new HashSet<int> { 0 });
        typeof(AgentNavigation).GetField("currentPathIndex", Any)!.SetValue(navigation, 0);
        typeof(AgentNavigation).GetField("currentPathProgress", Any)!.SetValue(navigation, 0f);

        Assert.That(navigation.TryTakeStepJump(out _, out _), Is.False);

        Kill(gate);
        Assert.That(navigation.TryTakeStepJump(out Vector3 from, out Vector3 to), Is.True);
        Assert.Multiple(() => {
            Assert.That(from.Y, Is.EqualTo(100).Within(5));
            Assert.That(to.Y, Is.EqualTo(-100).Within(5));
        });
    }
}
