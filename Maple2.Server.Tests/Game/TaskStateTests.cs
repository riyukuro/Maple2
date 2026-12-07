using System.Collections.Generic;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Model.Enum;

namespace Maple2.Server.Tests.Game;

// An npc's task queue: the highest task runs, and when it ends the next live one in the queue starts in the next update,
// past any task that ended while it waited.
public class TaskStateTests {
    private class Task(TaskState queue, NpcTaskPriority priority, bool endsOnResume = false) : TaskState.NpcTask(queue, priority) {
        public int Resumes;

        protected override void TaskResumed() {
            Resumes++;
            if (endsOnResume) {
                Cancel();
            }
        }
    }

    // A task cancelled while a higher one ran (a walk cancelled by a cast queued behind a stun) stays in the queue until
    // it reaches the top: when the higher one ends, the live task under it starts, not the cancelled one.
    [Test]
    public void TheNextTask_SkipsOneCancelledWhileWaiting() {
        var queue = new TaskState(null!);
        var walk = new Task(queue, NpcTaskPriority.IdleAction);
        queue.Update(0);
        var cast = new Task(queue, NpcTaskPriority.BattleAction);
        var stun = new Task(queue, NpcTaskPriority.Stun);
        cast.Cancel();
        queue.Update(0);
        Assert.That(stun.Status, Is.EqualTo(NpcTaskStatus.Running));

        stun.Completed();
        queue.Update(0);

        Assert.Multiple(() => {
            Assert.That(walk.Status, Is.EqualTo(NpcTaskStatus.Running));
            Assert.That(walk.Resumes, Is.EqualTo(2));
        });
    }

    // The same when the task that ends at once is the one that resumed (an emote the rig lacks).
    [Test]
    public void ATaskEndingAsItResumes_StartsTheNextLiveOne_InTheSameUpdate() {
        var queue = new TaskState(null!);
        var walk = new Task(queue, NpcTaskPriority.IdleAction);
        queue.Update(0);
        var cast = new Task(queue, NpcTaskPriority.BattleAction);
        var emote = new Task(queue, NpcTaskPriority.Stun, endsOnResume: true);
        var standby = new Task(queue, NpcTaskPriority.BattleStandby, endsOnResume: true);
        cast.Cancel();

        queue.Update(0);

        Assert.Multiple(() => {
            Assert.That(emote.IsDone, Is.True);
            Assert.That(standby.IsDone, Is.True);
            Assert.That(walk.Status, Is.EqualTo(NpcTaskStatus.Running));
        });
    }

    // Tasks that each queue another that ends as it resumes: the update stops after a bounded number of starts.
    [Test]
    public void TasksEndingAsTheyResume_TheUpdateEnds() {
        var queue = new TaskState(null!);
        var started = new List<Chain>();
        _ = new Chain(queue, started);

        queue.Update(0);

        Assert.That(started.Count, Is.InRange(1, (int) NpcTaskPriority.Count + 1));
    }

    private class Chain(TaskState queue, List<Chain> started) : TaskState.NpcTask(queue, NpcTaskPriority.Emote) {
        protected override void TaskResumed() {
            started.Add(this);
            _ = new Chain(queue, started);
        }
    }
}
