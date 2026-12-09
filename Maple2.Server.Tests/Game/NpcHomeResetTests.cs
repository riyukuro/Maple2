using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;

namespace Maple2.Server.Tests.Game;

// A monster whose battle ended out of reach of its home (pushed, knocked back or pulled onto a part of the mesh with no
// path back to its spawn) goes back to its spawn at once instead of standing stranded at the edge nearest home. One
// with a path home walks it. The mesh has two islands with a gap between them (NpcCastGapTests): the monster spawns on
// the near one (map x 1000).
public class NpcHomeResetTests : NpcCastFixture {
    private static readonly string[] Walker = ["Idle_A", "Attack_Idle_A", "Walk_A", "Run_A"];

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

    // The npc moved by a hit (a push lands on the mesh) and its battle over, with no player in sight.
    private void MoveAndEndBattle(Vector3 to) {
        Assert.That(npc.Navigation!.UpdatePosition(to), Is.True);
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

    // The reset is at once: the first update after the battle ended puts the npc at its spawn and sends it there.
    [Test]
    public void TheResetIsOneMoveSentToTheClients() {
        StartWalker();
        Vector3 home = npc.Origin;
        MoveAndEndBattle(new Vector3(-1000, 0, 0));
        test.TakeSent();

        RunTo(Field.FieldTick + 100);

        Assert.Multiple(() => {
            Assert.That(Ground(npc.Position, home), Is.LessThan(1));
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(Maple2.Model.Enum.ActorState.Walk));
            Assert.That(test.TakeSentOps(), Does.Contain(SendOp.NpcControl), "the new position goes to the clients");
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
        float largestStep = 0;
        Vector3 last = npc.Position;
        for (int i = 0; i < 300; i++) {
            RunTo(Field.FieldTick + 100);
            largestStep = System.MathF.Max(largestStep, Ground(npc.Position, last));
            last = npc.Position;
        }
        Assert.Multiple(() => {
            Assert.That(largestStep, Is.LessThan(50), "no jump");
            Assert.That(Ground(npc.Position, home), Is.GreaterThan(100), "never reset to its spawn");
            Assert.That(test.Errors, Is.Empty);
        });
    }
}
