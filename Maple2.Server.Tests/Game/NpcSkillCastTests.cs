using System;
using System.Linq;
using Maple2.Model.Enum;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Model.ActorStateComponent;
using Maple2.Server.Game.Util;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Tests.Game;

// An npc's skill cast: the use goes to the field with the motion's sequence, the npc stands in the skill state until the
// motion's "end" key, a later motion follows a finished one, and a cast the data cannot play is cancelled.
public class NpcSkillCastTests : NpcCastFixture {
    private static readonly string[] Rig = ["Idle_A", "Attack_Idle_A", "Attack_01_A", "Attack_02_A"];

    [Test]
    public void Cast_UsesTheSkill_AndPlaysTheMotionSequence() {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));

        NpcTask task = Cast(50100001);

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False);
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.PcSkill));
            Assert.That(npc.MovementState.CastTask, Is.SameAs(task));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Attack_01_A"));
            Assert.That(Sent(SendOp.SkillUse, out _), Is.GreaterThanOrEqualTo(1));
        });
    }

    [Test]
    public void EndKey_CompletesTheCast_AndTheNpcIdles() {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));
        NpcTask task = Cast(50100001);

        npc.MovementState.StateSkillEvent("end");

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.MovementState.CastTask, Is.Null);
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.PcSkill));
        });
    }

    // A skill of two motions: the end of the first starts the second, whose end completes the cast.
    [Test]
    public void EndKey_StartsTheNextMotion_UntilTheLast() {
        StartCaster(Rig, Skill(50100002, ("Attack_01_A", "p0"), ("Attack_02_A", "p1")));
        NpcTask task = Cast(50100002);

        npc.MovementState.StateSkillEvent("end");
        Assert.That(task.IsDone, Is.False);
        Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Attack_02_A"));

        npc.MovementState.StateSkillEvent("end");
        Assert.That(task.IsDone, Is.True);
    }

    // A motion that plays nothing after one that does ends the cast with the motion before it.
    [Test]
    public void LaterMotionWithoutASequence_EndsTheCastAfterTheFirst() {
        StartCaster(Rig, Skill(50100003, ("Attack_01_A", "p0"), ("", "")));
        NpcTask task = Cast(50100003);

        npc.MovementState.StateSkillEvent("end");

        Assert.That(task.IsDone, Is.True);
    }

    // A skill the field does not know, or whose sequence the npc's model lacks, is cancelled without the skill state.
    [Test]
    public void UnknownSkill_IsCancelled() {
        StartCaster(Rig);

        NpcTask task = Cast(50109999);

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.PcSkill));
        });
    }

    [Test]
    public void SequenceTheModelLacks_IsCancelled() {
        StartCaster(Rig, Skill(50100004, ("Attack_09_Z", "p0")));

        NpcTask task = Cast(50100004);

        Assert.That(task.IsDone, Is.True);
    }

    // A skill with no sequence at all fires its first attack with the cast and ends.
    [Test]
    public void SkillWithoutSequences_FiresAtOnce_AndEnds() {
        StartCaster(Rig, Skill(50100005, ("", "p0")));

        NpcTask task = Cast(50100005);

        Assert.That(task.IsDone, Is.True);
    }

    // A keyframe with no cast running cancels the task that is there.
    [Test]
    public void SkillKey_WithoutACast_DoesNothing() {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));

        Assert.DoesNotThrow(() => npc.MovementState.StateSkillEvent("end"));
    }

    // A walk that ends while a cast runs over it (the chase the AI drops under the cast, a script's MoveNpc that cancels
    // the walk) leaves the npc in the skill state: the cast's sequence plays on and its end key ends the cast. Lennon
    // (21900093) in Root of Darkness stood idle with his cast running for good, the trigger's MoveNpc waiting under it.
    [Test]
    public void WalkEndingUnderACast_LeavesTheCastRunning() {
        StartCaster(["Idle_A", "Attack_Idle_A", "Attack_01_A", "Walk_A", "Run_A"], Skill(50100001, ("Attack_01_A", "p0")));
        NpcTask task = Cast(50100001);
        Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.PcSkill));
        // The AI's chase, queued under the running cast (a lower priority: it waits there).
        NpcTask walk = npc.MovementState.TryMoveTo(new System.Numerics.Vector3(1800, 0, 0), true);
        npc.TaskState.Update(Field.FieldTick);
        Assert.That(walk.Status, Is.EqualTo(Maple2.Server.Game.Model.Enum.NpcTaskStatus.Pending));

        walk.Cancel();
        npc.MovementState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(walk.IsDone, Is.True);
            Assert.That(task.IsDone, Is.False);
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.PcSkill));
            Assert.That(npc.Animation.PlayingSequence?.Name, Is.EqualTo("Attack_01_A"));
        });
        npc.MovementState.StateSkillEvent("end");
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.MovementState.CastTask, Is.Null);
        });
    }

    // A cast whose sequence stopped playing (another one took the actor's animation) gets no more keys: it ends, and the
    // npc idles, instead of running on with the AI waiting on it.
    [Test]
    public void CastWhoseSequenceStopped_Ends() {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));
        NpcTask task = Cast(50100001);

        npc.Animation.TryPlaySequence("Attack_Idle_A", 1f, Maple2.Server.Game.Model.Enum.AnimationType.Misc);
        npc.MovementState.Update(Field.FieldTick);

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.MovementState.CastTask, Is.Null);
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.PcSkill));
        });
    }

    // Cancelling a running cast drops the skill state.
    [Test]
    public void CancelledCast_LeavesTheSkillState() {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));
        NpcTask task = Cast(50100001);

        task.Cancel();

        Assert.Multiple(() => {
            Assert.That(npc.MovementState.CastTask, Is.Null);
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.PcSkill));
        });
    }

    // The key of an attack point fires that attack at the npc's target: a player in the box takes the hit (a damage
    // packet), one beyond it does not.
    [TestCase(950f, true)]
    [TestCase(-1500f, false)]
    public void AttackKey_HitsATargetInTheBox(float playerX, bool hit) {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));
        test.Session.Player.Position = new System.Numerics.Vector3(playerX, 0, 0);
        Cast(50100001);
        test.TakeSent();

        npc.MovementState.StateSkillEvent("p0");

        Assert.That(Sent(SendOp.SkillDamage, out _) > 0, Is.EqualTo(hit));
    }

    // A key the motion does not name sends nothing; the move keys of a motion without a distance change nothing.
    [Test]
    public void OtherKeys_DoNothing() {
        StartCaster(Rig, Skill(50100001, ("Attack_01_A", "p0")));
        NpcTask task = Cast(50100001);
        test.TakeSent();

        npc.MovementState.StateSkillEvent("move0");
        npc.MovementState.StateSkillEvent("move1");
        npc.MovementState.StateSkillEvent("other");

        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False);
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0));
        });
    }

    private static readonly System.Collections.Generic.Dictionary<string, (string Name, float Time)[]> DashKeys = new() {
        ["Attack_01_A"] = [("move0", 0.5f), ("move1", 1.5f), ("end", 2.5f)],
    };

    // Runs the animation and the npc's movement update in 100 ms steps from the cast's start for the given ms.
    private void Play(int ms) {
        long start = Field.FieldTick;
        for (int elapsed = 0; elapsed <= ms; elapsed += 100) {
            long tick = start + elapsed;
            typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Animation.Update(tick);
            npc.MovementState.Update(tick);
        }
    }

    // KR movedistance (the cast's dash): the client moves the npc by that much along its facing between the sequence's
    // move0 and move1 keys (CSkillRecord::FUN_141759b60 over StateSkill::CalcSkillDuration); the server's position follows.
    [Test]
    public void MoveKeys_DashTheNpcByItsMoveDistance() {
        StartCaster(Rig, DashKeys, Skill(50100010, 300f, ("Attack_01_A", "p0")));
        System.Numerics.Vector3 start = npc.Position;
        System.Numerics.Vector3 front = npc.Transform.FrontAxis;
        Cast(50100010);

        Play(900);
        float midway = System.Numerics.Vector3.Distance(npc.Position, start);
        Play(2600);
        float end = System.Numerics.Vector3.Distance(npc.Position, start);

        Assert.Multiple(() => {
            Assert.That(midway, Is.GreaterThan(0).And.LessThan(300));
            Assert.That(end, Is.EqualTo(300).Within(5));
            Assert.That(System.Numerics.Vector3.Dot(System.Numerics.Vector3.Normalize(npc.Position - start), front), Is.GreaterThan(0.99f));
        });
    }

    // A dash that would end off the navmesh stops at the mesh's edge, as the client ends the whole motion at the first
    // block (CLinearMotionController zeroes its duration): the npc moved toward the edge, is on the mesh and on its boundary, and the cast still ends.
    [Test]
    public void MoveKeys_DashTowardTheEdge_StopsAtTheEdge() {
        StartCaster(Rig, DashKeys, Skill(50100011, 1_000_000f, ("Attack_01_A", "p0")));
        System.Numerics.Vector3 start = npc.Position;
        Cast(50100011);

        Play(3000);
        DotRecast.Core.Numerics.RcVec3f nav = Maple2.Tools.DotRecast.DotRecastHelper.ToNavMeshSpace(npc.Position);

        Assert.Multiple(() => {
            Assert.That(System.Numerics.Vector3.Distance(npc.Position, start), Is.GreaterThan(100).And.LessThan(10_000));
            Assert.That(npc.Navigation!.UpdatePosition(npc.Position), Is.True, "still on the mesh");
            Assert.That(Math.Min(Math.Min(20 - Math.Abs(nav.X), 20 - Math.Abs(nav.Z)), 1), Is.LessThan(0.2f), "on the boundary");
        });
    }

    // A field monster in the middle of a skill cast when its 8 s abandon time comes keeps its target until the cast
    // ends (the cast's attacks go to the target, and the battle flag stays on); it gives up once the cast is over.
    [Test]
    public void Abandon_WaitsForTheCastToEnd() {
        StartCaster(Rig, new System.Collections.Generic.Dictionary<string, (string Name, float Time)[]> {
            ["Attack_01_A"] = [("end", 1.5f)],
        }, Skill(50100001, ("Attack_01_A", "")));
        typeof(FieldNpc).GetField("<Owner>k__BackingField", Any)!.SetValue(npc,
            System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Maple2.Server.Game.Model.FieldMobSpawn)));
        long start = Field.FieldTick;

        RunNpc(start + 7000);
        NpcTask task = Cast(50100001);
        RunNpc(start + 8100);
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False, "mid-cast");
            Assert.That(npc.BattleState.TargetId, Is.Not.Zero);
            Assert.That(npc.BattleState.Abandoned, Is.False);
            Assert.That(npc.BattleState.InBattle, Is.True);
        });

        RunNpc(start + 8500); // the end key
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.BattleState.TargetId, Is.Zero);
            Assert.That(npc.BattleState.LostReason, Is.EqualTo("abandoned"));
            Assert.That(npc.BattleState.Abandoned, Is.True);
        });
    }

    private sealed class Sink : ILogEventSink {
        public readonly System.Collections.Generic.List<LogEvent> Events = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    // The caster's model has no animation row (no rig): a model name of its own per test, as the warning is once per model.
    private string StartRiglessCaster(Sink log, params Maple2.Model.Metadata.SkillMetadata[] skills) {
        string model = "no_row_" + Guid.NewGuid().ToString("N");
        CasterMetadata = AiStateTests.Npc(CasterId) with { Model = new Maple2.Model.Metadata.NpcMetadataModel(model, 1, 1) };
        MovementState.NoRigLog = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(log).CreateLogger();
        StartCaster(Rig, skills);
        Assert.That(npc.Animation.RigMetadata, Is.Null);
        test.Session.Player.Position = new System.Numerics.Vector3(950, 0, 0);
        return model;
    }

    private static int Warnings(Sink log, string model) => log.Events.Count(e => e.Level == LogEventLevel.Warning
        && e.Properties.TryGetValue("Model", out LogEventPropertyValue? value) && value is ScalarValue { Value: string named } && named == model);

    private Serilog.ILogger? noRigLog;

    [SetUp]
    public void KeepNoRigLog() => noRigLog = MovementState.NoRigLog;

    [TearDown]
    public void RestoreNoRigLog() => MovementState.NoRigLog = noRigLog!;

    // Runs the npc's movement update in 100 ms steps after the current field tick up to the tick.
    private void Step(long until) {
        for (long tick = Field.FieldTick + 100; tick <= until; tick += 100) {
            typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Animation.Update(tick);
            npc.MovementState.Update(tick);
        }
    }

    // A model with no animation row: each motion stands in the skill state for NoRigMotionMs, its attacks fire when
    // that time is up (none at the cast's start), then the next motion is cast; the last one ends the cast. The cast
    // never ends in the update it started, so an AI node with no cooltime cannot cast again on every tick.
    [Test]
    public void ModelWithoutRow_FiresAtTheMotionsEnd_AndChainsMotions() {
        var log = new Sink();
        string model = StartRiglessCaster(log, Skill(50100020, ("Attack_01_A", "p0"), ("Attack_02_A", "p1")));
        long start = Field.FieldTick;

        NpcTask task = Cast(50100020);
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False);
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.PcSkill));
            Assert.That(npc.MovementState.CastTask, Is.SameAs(task));
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0), "no hit at the cast's start");
        });

        Step(start + SkillCastRules.NoRigMotionMs - 100);
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False);
            Assert.That(npc.MovementState.State, Is.EqualTo(ActorState.PcSkill));
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0), "no hit before the motion's time");
        });

        Step(start + SkillCastRules.NoRigMotionMs);
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False, "the second motion runs");
            Assert.That(test.TakeSent().Select(TestGameSession.Op).ToList(), Does.Contain(SendOp.SkillDamage).And.Contain(SendOp.SkillUse),
                "motion 0 hits and motion 1 is cast");
        });

        Step(start + 2 * SkillCastRules.NoRigMotionMs - 100);
        Assert.Multiple(() => {
            Assert.That(task.IsDone, Is.False);
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0));
        });

        Step(start + 2 * SkillCastRules.NoRigMotionMs);
        Assert.Multiple(() => {
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.GreaterThan(0), "motion 1 hits");
            Assert.That(task.IsDone, Is.True);
            Assert.That(npc.MovementState.CastTask, Is.Null);
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.PcSkill));
            Assert.That(Warnings(log, model), Is.EqualTo(1));
        });
    }

    // A cast cancelled before its time is up fires nothing.
    [Test]
    public void ModelWithoutRow_CancelledCast_FiresNothing() {
        var log = new Sink();
        StartRiglessCaster(log, Skill(50100020, ("Attack_01_A", "p0")));
        long start = Field.FieldTick;
        NpcTask task = Cast(50100020);

        task.Cancel();
        Step(start + 2 * SkillCastRules.NoRigMotionMs);

        Assert.Multiple(() => {
            Assert.That(Sent(SendOp.SkillDamage, out _), Is.EqualTo(0));
            Assert.That(npc.MovementState.State, Is.Not.EqualTo(ActorState.PcSkill));
        });
    }

    // The warning names the npc and its model once per model, however often its npcs cast.
    [Test]
    public void ModelWithoutRow_LogsOncePerModel() {
        var log = new Sink();
        string model = StartRiglessCaster(log, Skill(50100020, ("Attack_01_A", "p0")));

        NpcTask first = Cast(50100020);
        Step(Field.FieldTick + SkillCastRules.NoRigMotionMs);
        Assert.That(first.IsDone, Is.True);
        Cast(50100020);

        Assert.Multiple(() => {
            Assert.That(Warnings(log, model), Is.EqualTo(1));
            Assert.That(log.Events[0].Properties["NpcId"].ToString(), Is.EqualTo(CasterId.ToString()));
        });
    }

    // The npc's animation and update in 100 ms steps up to the tick.
    private void RunNpc(long until) {
        for (long tick = Field.FieldTick + 100; tick <= until; tick += 100) {
            typeof(Maple2.Server.Game.Manager.Field.FieldManager).GetField("<FieldTick>k__BackingField", Any)!.SetValue(Field, tick);
            npc.Animation.Update(tick);
            npc.Update(tick);
        }
    }
}
