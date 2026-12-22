using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model;
using System;
using System.Reflection;
using System.Collections.Generic;
using System.Numerics;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// The keys the animation sends while an npc casts (AnimationManager.Update): a key at 0 s comes on the sequence's
// first update, as the client's sequence throws its start frame's keys on its first update
// (NiControllerSequence::ThrowAllTextKeys, m_bNeedFirstTextKey), and once a key started the next motion the old
// sequence's later keys are not sent.
[NonParallelizable]
public class AnimationKeyTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_F", "Attack_02_F"];

    // Alon 60000201's motions: the attack point at 0 s, the end key later.
    private static readonly Dictionary<string, (string Name, float Time)[]> ZeroKeys = new() {
        ["Attack_01_F"] = [("p0", 0f), ("end", 1.2f)],
    };

    // The first motion's sequence lists a key of the second motion's point after its end key, at the same time.
    private static readonly Dictionary<string, (string Name, float Time)[]> AfterEndKeys = new() {
        ["Attack_01_F"] = [("p1", 0.3f), ("end", 1.0f), ("p1", 1.0f)],
        ["Attack_02_F"] = [("p1", 0.5f), ("end", 1.0f)],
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

    [Test]
    public void KeysAfterTheEndKey_DoNotReachTheNextMotion() {
        StartCaster(Rig, AfterEndKeys, Skill(50100032, ("Attack_01_F", "p0"), ("Attack_02_F", "p1")));
        NpcTask task = Cast(50100032);
        InTheBox();

        Play(1100);
        int atEnd = Sent(SendOp.SkillDamage, out _);
        Play(1500);
        int second = Sent(SendOp.SkillDamage, out _);

        Assert.Multiple(() => {
            Assert.That(atEnd, Is.EqualTo(1), "the first motion's keyless point at its end key, not the second motion's point");
            Assert.That(second, Is.EqualTo(1), "the second motion's point at its own key");
            Assert.That(task.IsDone, Is.True);
        });
    }

    // A sequence told to loop (SetLoopSequence, a player's held skill) sends its keys and goes back to loopstart once,
    // as the client's skill state does at loopend while the skill is held (StateSkill::TextKeyEvent). No key came while
    // it was told to: neither the attack points nor loopend, so it ran past its end without a loop.
    [Test]
    public void ASequenceToldToLoop_SendsItsKeysAndGoesBackOnce() {
        StartCaster(Rig, new Dictionary<string, (string Name, float Time)[]> {
            ["Attack_01_F"] = [("loopstart", 0.25f), ("p0", 0.55f), ("loopend", 1.05f), ("end", 1.55f)],
        }, Skill(50100036, ("Attack_01_F", "p0")));
        NpcTask task = Cast(50100036);
        InTheBox();
        npc.Animation.SetLoopSequence(true, true);

        Play(1000);
        int first = Sent(SendOp.SkillDamage, out _);
        Play(1000);
        int second = Sent(SendOp.SkillDamage, out _);
        bool looping = !task.IsDone;
        Play(500);

        Assert.That((first, second, looping, task.IsDone), Is.EqualTo((1, 1, true, true)));
    }

    // The next motion a key event started keeps its cast skill (AnimationRecord.Skill, which an additional effect's
    // activeSkill condition reads, SkillUtils): the queued play dropped it.
    [Test]
    public void NextMotionFromTheEndKey_KeepsTheCastSkill() {
        StartCaster(Rig, AfterEndKeys, Skill(50100034, ("Attack_01_F", "p0"), ("Attack_02_F", "p1")));
        Cast(50100034);
        InTheBox();

        Play(1100);

        Assert.Multiple(() => {
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Attack_02_F"));
            Assert.That(npc.Animation.Current?.Skill?.Id, Is.EqualTo(50100034));
        });
    }

    // A key event that fails ends its own update only: the next sequence plays at once. Before, it was queued behind an
    // update that never ended.
    [Test]
    public void AFailedKeyEvent_TheNextSequenceStillPlays() {
        StartCaster(Rig, ZeroKeys, Skill(50100035, ("Attack_01_F", "p0")));
        Cast(50100035);
        FieldInfo movement = typeof(FieldNpc).GetField(nameof(FieldNpc.MovementState), Any)!;
        object state = movement.GetValue(npc)!;
        movement.SetValue(npc, null);
        Assert.Throws<NullReferenceException>(() => {
            for (int i = 0; i <= 3; i++) {
                npc.Animation.Update(Field.FieldTick + i * 100);
            }
        });
        movement.SetValue(npc, state);

        npc.Animation.TryPlaySequence("Attack_02_F", 1f, AnimationType.Misc);

        Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Attack_02_F"));
    }
}
