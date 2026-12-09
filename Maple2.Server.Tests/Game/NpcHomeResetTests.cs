using System.Numerics;
using System.Runtime.CompilerServices;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Trigger;

namespace Maple2.Server.Tests.Game;

// A monster whose battle ended out of reach of its home (pushed, knocked back or pulled onto a part of the mesh with no
// path back to its spawn) goes back to its spawn once the battle has stayed over for one target search, instead of
// standing stranded at the edge nearest home. One with a path home walks it. The mesh has two islands with a gap
// between them (NpcCastGapTests): the monster spawns on the near one (map x 1000).
public class NpcHomeResetTests : NpcCastFixture {
    internal static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];

    protected override Navigation BuildNavigation() => NpcCastGapTests.TwoIslands();

    private void StartWalker() {
        NpcMetadata walker = AiStateTests.Npc(CasterId);
        CasterMetadata = walker with { Action = walker.Action with { WalkSpeed = 60, RunSpeed = 150 } };
        StartCaster(Walker);
        RunTo(Field.FieldTick + 500);
        Assert.That(npc.BattleState.InBattle, Is.True);
    }

    private void RunTo(long until) {
        for (long tick = Field.FieldTick + 100; tick <= until; tick += 100) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Update(tick);
        }
    }

    // Runs the given time and returns the largest move of one tick.
    private float LargestStep(int ms) {
        float largest = 0;
        Vector3 last = npc.Position;
        for (int elapsed = 0; elapsed < ms; elapsed += 100) {
            RunTo(Field.FieldTick + 100);
            largest = System.MathF.Max(largest, Ground(npc.Position, last));
            last = npc.Position;
        }
        return largest;
    }

    // The npc moved by a hit (a push lands on the mesh) and its battle over, with no player in sight.
    private void MoveAndEndBattle(Vector3 to) {
        Assert.That(npc.Navigation!.UpdatePosition(to), Is.True);
        EndBattle();
    }

    private void EndBattle() {
        test.Session.Player.Position = new Vector3(0, 100000, 0);
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
    }

    private static float Ground(Vector3 a, Vector3 b) => Vector2.Distance(new Vector2(a.X, a.Y), new Vector2(b.X, b.Y));

    [Test]
    public void PushedOntoAPartWithNoWayHome_GoesBackToItsSpawn() {
        StartWalker();
        Vector3 home = npc.Origin;
        MoveAndEndBattle(new Vector3(-1000, 0, 0));
        test.TakeSent();

        RunTo(Field.FieldTick + 30000);

        Assert.Multiple(() => {
            Assert.That(Ground(npc.Position, home), Is.LessThan(50), $"at its spawn, not stranded at {npc.Position}");
            Assert.That(npc.BattleState.TargetId, Is.Zero);
            Assert.That(npc.IsDead, Is.False);
        });
        Assert.That(test.Errors, Is.Empty);
    }

    // The reset waits for one target search with no new target (600 ms), then puts the npc at its spawn in one move
    // and sends it there.
    [Test]
    public void TheResetComesAfterOneTargetSearch_AsOneMoveSentToTheClients() {
        StartWalker();
        Vector3 home = npc.Origin;
        MoveAndEndBattle(new Vector3(-1000, 0, 0));

        RunTo(Field.FieldTick + 500);
        Assert.That(Ground(npc.Position, home), Is.GreaterThan(1000), "not before the search");
        test.TakeSent();

        RunTo(Field.FieldTick + 200);

        Assert.Multiple(() => {
            Assert.That(Ground(npc.Position, home), Is.LessThan(1));
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(Maple2.Model.Enum.ActorState.Walk));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.NpcControl), "the new position goes to the clients");
        });
    }

    // Mid-fight on the far part, the target is lost (dies) while the next search is 400 ms away and a player stands in
    // reach: the search takes that player and the fight goes on where it is, with no reset in the gap.
    [Test]
    public void ATargetLostInTheSearchGap_IsReplaced_NoReset() {
        StartWalker();
        Vector3 there = new(-1000, 0, 0);
        Assert.That(npc.Navigation!.UpdatePosition(there), Is.True);
        typeof(BattleState).GetField("target", Any)!.SetValue(npc.BattleState, null);
        typeof(BattleState).GetField("nextTargetSearchTick", Any)!.SetValue(npc.BattleState, Field.FieldTick + 400);
        test.Session.Player.Position = new Vector3(-900, 0, 0);

        float largestStep = LargestStep(3000);

        Assert.Multiple(() => {
            Assert.That(npc.BattleState.InBattle, Is.True, "a new target");
            Assert.That(largestStep, Is.LessThan(50), "no reset");
            Assert.That(Ground(npc.Position, there), Is.LessThan(300), $"still on the far part, at {npc.Position}");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // An AI jump node flies the npc to the other part and its battle ends in the air: the reset is judged where it lands
    // and puts it back at its spawn once the delay is over.
    [Test]
    public void ABattleEndingInAJumpToThePartWithNoWayHome_ResetsOnceLanded() {
        StartWalker();
        Vector3 home = npc.Origin;
        Vector3 from = npc.Position;
        Vector3 to = new(-1000, 0, 0);
        Assert.That(npc.Navigation!.UpdatePosition(to), Is.True);
        npc.MovementState.StartJump(from, to, 1f, 1f);
        EndBattle();

        RunTo(Field.FieldTick + 300);
        Assert.That(npc.MovementState.IsJumping, Is.True, "still in the air");

        RunTo(Field.FieldTick + 3000);

        Assert.Multiple(() => {
            Assert.That(npc.MovementState.IsJumping, Is.False);
            Assert.That(Ground(npc.Position, home), Is.LessThan(50), $"at its spawn, not stranded at {npc.Position}");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A trigger's move to a position (MoveNpcToPos, a boss sent to a stage area) keeps the npc there: the agent moves
    // too and the spawn goes with it, so a battle ending there neither resets it nor walks it back.
    [Test]
    public void ATriggerMoveToTheOtherPart_KeepsTheNpcThere() {
        StartWalker();
        npc.SpawnPointId = 7;
        Vector3 stage = new(-1000, 0, 0);

        Trigger().MoveNpcToPos(7, stage, Vector3.Zero);
        Assert.Multiple(() => {
            Assert.That(Ground(npc.Navigation!.GetAgentPosition(), stage), Is.LessThan(50), "the agent moved with it");
            Assert.That(Ground(npc.Origin, stage), Is.LessThan(50), "its home moved with it");
        });
        EndBattle();

        float largestStep = LargestStep(30000);

        Assert.Multiple(() => {
            Assert.That(largestStep, Is.LessThan(50), "no reset");
            Assert.That(Ground(npc.Position, stage), Is.LessThan(100), $"on the stage, at {npc.Position}");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    // A monster with a path home walks it: no reset.
    [Test]
    public void MovedOnItsOwnPart_StartsWalkingHome() {
        StartWalker();
        Vector3 home = npc.Origin;
        Vector3 away = new(1900, 0, 0);
        MoveAndEndBattle(away);

        RunTo(Field.FieldTick + 100);
        Assert.Multiple(() => {
            Assert.That(npc.MovementState.State, Is.EqualTo(Maple2.Model.Enum.ActorState.Walk), "the walk home");
            Assert.That(Ground(npc.Position, away), Is.LessThan(100), "no snap home");
        });
        // The test model's walk lasts one tick, so the walk itself goes nowhere here; what counts is that over 30 s the npc
        // never jumps (a reset would move it 900 in one tick) and is never put back at its spawn.
        float largestStep = LargestStep(30000);
        Assert.Multiple(() => {
            Assert.That(largestStep, Is.LessThan(50), "no jump");
            Assert.That(Ground(npc.Position, home), Is.GreaterThan(100), "never reset to its spawn");
            Assert.That(test.Errors, Is.Empty);
        });
    }

    private TriggerContext Trigger() {
        var trigger = (FieldTrigger) RuntimeHelpers.GetUninitializedObject(typeof(FieldTrigger));
        typeof(FieldEntity<TriggerModel>).GetField("<Field>k__BackingField", Any)!.SetValue(trigger, Field);
        typeof(FieldEntity<TriggerModel>).GetField("<Value>k__BackingField", Any)!.SetValue(trigger, new TriggerModel(9, "test", Vector3.Zero, Vector3.Zero));
        return new TriggerContext(trigger);
    }
}
