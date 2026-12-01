using System.Collections.Generic;
using System.Numerics;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// The keys the animation sends while an npc casts (AnimationManager.Update): a key at 0 s comes on the sequence's
// first update, as the client's sequence throws its start frame's keys on its first update
// (NiControllerSequence::ThrowAllTextKeys, m_bNeedFirstTextKey).
[NonParallelizable]
public class AnimationKeyTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_F", "Attack_02_F"];

    // Alon 60000201's motions: the attack point at 0 s, the end key later.
    private static readonly Dictionary<string, (string Name, float Time)[]> ZeroKeys = new() {
        ["Attack_01_F"] = [("p0", 0f), ("end", 1.2f)],
    };

    // move0 at 0 s, as on 42 KR npc motions with a movedistance (skill 49301531's first motion among them).
    private static readonly Dictionary<string, (string Name, float Time)[]> DashAtZeroKeys = new() {
        ["Attack_01_F"] = [("move0", 0f), ("move1", 1.0f), ("end", 1.5f)],
    };

    private void InTheBox() {
        test.Session.Player.Position = new Vector3(950, 0, 0);
        test.TakeSent();
    }

    // Runs the animation and the npc's movement update in 100 ms steps from the current tick for the given ms.
    private void Play(int ms) {
        long start = Field.FieldTick;
        for (int elapsed = 0; elapsed <= ms; elapsed += 100) {
            long tick = start + elapsed;
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Animation.Update(tick);
            npc.MovementState.Update(tick);
        }
    }

    [Test]
    public void PointAtZeroSeconds_HitsOnTheFirstUpdate_Once() {
        StartCaster(Rig, ZeroKeys, Skill(50100031, ("Attack_01_F", "p0")));
        NpcTask task = Cast(50100031);
        InTheBox();

        Play(300);
        int first = Sent(SendOp.SkillDamage, out _);
        Play(1500);
        int rest = Sent(SendOp.SkillDamage, out _);

        Assert.Multiple(() => {
            Assert.That(first, Is.EqualTo(1), "the 0 s point hits on the first update");
            Assert.That(rest, Is.EqualTo(0), "and not again at the end key");
            Assert.That(task.IsDone, Is.True);
        });
    }

    // A motion whose move0 key is at 0 s dashes by its movedistance from its first update.
    [Test]
    public void MoveKeyAtZeroSeconds_DashesTheNpc() {
        StartCaster(Rig, DashAtZeroKeys, Skill(50100033, 300f, ("Attack_01_F", "p0")));
        Vector3 start = npc.Position;
        Cast(50100033);

        Play(1600);

        Assert.That(Vector3.Distance(npc.Position, start), Is.EqualTo(300).Within(5));
    }
}
