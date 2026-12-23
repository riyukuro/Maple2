using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.ActorStateComponent;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// A dash runs from its sequence's move0 key to its move1 key, also when move1 comes after the end key: the client takes the
// dash's time from the two keys (StateSkill::TextKeyEvent, stateskill.cpp:962-972). Retail: Dr. Pippy 24000615's 60048011
// (Attack_02_Y, end 0.8 s, move1 1.447 s) moved the full movedistance and was followed after 1.50 s.
[NonParallelizable]
public class NpcDashPastEndTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_02_Y", "Attack_01_D"];

    private static readonly Dictionary<string, (string Name, float Time)[]> Keys = new() {
        ["Attack_02_Y"] = [("move0", 0.02f), ("p0", 0.1f), ("end", 0.8f), ("move1", 1.447f)],
        ["Attack_01_D"] = [("move0", 0.1f), ("p0", 0.3f), ("move1", 0.5f), ("end", 0.5f)],
    };

    private Vector3 start;

    private NpcTask Begin(params SkillMetadata[] skills) {
        StartCaster(Rig, Keys, skills);
        start = npc.Position;
        test.TakeSent();
        return Cast(skills[0].Id);
    }

    // Plays up to so many ms or to the task's end: the time played.
    private int Play(NpcTask task, int ms, int step = 10) {
        long from = Field.FieldTick;
        for (int elapsed = step; elapsed <= ms; elapsed += step) {
            typeof(FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, from + elapsed);
            npc.Animation.Update(from + elapsed);
            npc.MovementState.Update(from + elapsed);
            if (task.IsDone) {
                return elapsed;
            }
        }
        return ms;
    }

    private float Moved => Vector3.Distance(npc.Position, start);

    [TestCase(10)]
    [TestCase(100)]
    public void TheDashRunsToMove1(int step) {
        NpcTask task = Begin(Skill(60048011, 650f, ("Attack_02_Y", "p0")));
        int length = Play(task, 5000, step);

        Assert.Multiple(() => {
            Assert.That(length, Is.InRange(1447, 1447 + 2 * step));
            Assert.That(Moved, Is.EqualTo(650).Within(5));
        });
    }

    // Without a movedistance the end key ends the motion, whatever keys come later.
    [Test]
    public void NoDash_EndsAtTheEndKey() {
        NpcTask task = Begin(Skill(60048012, 0f, ("Attack_02_Y", "p0")));

        Assert.That(Play(task, 5000), Is.EqualTo(800).Within(20));
    }

    // move1 at the end key, the usual dash: as long as before, and its last step is made.
    [TestCase(10)]
    [TestCase(100)]
    public void Move1AtTheEndKey_MakesTheLastStep(int step) {
        NpcTask task = Begin(Skill(60048013, 300f, ("Attack_01_D", "p0")));
        int length = Play(task, 5000, step);

        Assert.Multiple(() => {
            Assert.That(length, Is.EqualTo(500).Within(step));
            Assert.That(Moved, Is.EqualTo(300).Within(5));
        });
    }

    // The skill's next motion starts when the dash is over.
    [Test]
    public void TheNextMotionWaitsForTheDash() {
        SkillMetadata skill = Skill(60048014, 650f, ("Attack_02_Y", "p0"), ("Attack_01_D", "p0"));
        skill = skill with {
            Data = skill.Data with {
                Motions = [skill.Data.Motions[0], skill.Data.Motions[1] with { MotionProperty = skill.Data.Motions[1].MotionProperty with { MoveDistance = 0 } }],
            },
        };
        NpcTask task = Begin(skill);
        Assert.That(Sent(SendOp.SkillUse, out _), Is.EqualTo(1), "the first motion's use");
        Play(task, 1400);
        int early = Sent(SendOp.SkillUse, out _);
        int length = 1400 + Play(task, 5000);
        int late = Sent(SendOp.SkillUse, out _);

        Assert.Multiple(() => {
            Assert.That(early, Is.Zero, "the second motion's use before move1");
            Assert.That(late, Is.EqualTo(1), "the second motion's use");
            Assert.That(length, Is.EqualTo(1447 + 500).Within(40));
            Assert.That(Moved, Is.EqualTo(650).Within(5));
        });
    }

    // A cast that ends between the end key and move1 leaves nothing of its dash to the next cast.
    [TestCase(false)]
    [TestCase(true)]
    public void ACastCutShort_LeavesNoDashBehind(bool stun) {
        NpcTask task = Begin(Skill(60048011, 650f, ("Attack_02_Y", "p0")), Skill(60048012, 0f, ("Attack_02_Y", "p0")));
        Play(task, 1000);
        Assert.That(task.IsDone, Is.False);
        if (stun) {
            npc.MovementState.SetStunned(true);
            npc.MovementState.SetStunned(false);
        } else {
            task.Cancel();
        }
        Vector3 stopped = npc.Position;

        NpcTask next = Cast(60048012);
        Assert.Multiple(() => {
            Assert.That(Play(next, 5000), Is.EqualTo(800).Within(20));
            Assert.That(Vector3.Distance(npc.Position, stopped), Is.LessThan(1));
        });
    }
}
