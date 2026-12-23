using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using System.Numerics;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public partial class MovementState {
    public class NpcSkillCastTask : NpcTask {
        private readonly MovementState movement;

        public SkillRecord? Cast;
        public int SkillId { get; init; }
        public short SkillLevel { get; init; }
        public long SkillUid { get; init; }
        public int FaceTarget;
        public Vector3 FacePos;
        // The AI skill node's faceTargetTick (ms): with faceTarget 3 the npc keeps turning to its target that long from
        // the cast start (FaceTrackUntil, field tick), as AI_Primadonna's rose vines aim at the player while they grow.
        public int FaceTargetTick;
        public long FaceTrackUntil;
        // A motion of a model with no animation row (SkillCastRules.CastStart.NoRig): the field tick its attacks fire at and
        // the next motion starts or the cast ends (0: none waiting).
        public long NoRigEndTick;
        // What the running motion still does after its end key (MovementState.WaitsAfterEnd): the passes left of a
        // loopCount on a sequence without a loop, the field tick of the next one, and whether the motion waits at all.
        public bool AfterEnd;
        public int EndPasses;
        public long NextEndPassTick;

        public NpcSkillCastTask(TaskState queue, MovementState movement, int id, short level, int faceTarget, Vector3 facePos, long uid, int faceTargetTick = 0) : base(queue, NpcTaskPriority.BattleAction) {
            this.movement = movement;
            SkillId = id;
            SkillLevel = level;
            SkillUid = uid;
            FaceTarget = faceTarget;
            FacePos = facePos;
            FaceTargetTick = faceTargetTick;
        }

        protected override void TaskResumed() {
            movement.SkillCast(this, SkillId, SkillLevel, SkillUid, 0);
        }

        protected override void TaskFinished(bool isCompleted) {
            movement.castSkill = null;
            movement.actor.Field.ForceZones.End(movement.actor.ObjectId, Environment.TickCount64);
            movement.CastTask = null;
            NoRigEndTick = 0;
            AfterEnd = false;
            movement.Idle();
            movement.actor.AppendDebugMessage((isCompleted ? "Finished" : "Canceled") + " cast\n");
        }
    }

    private void SkillCastFaceTarget(SkillMetadata metadata, byte motion, IActor target, int faceTarget) {
        Vector3 offset = target.Position - actor.Position;
        float distance = offset.LengthSquared();
        // A target on the caster's own spot (the caster itself, or one standing on it) gives no direction: keep the facing.
        if (!float.IsFinite(distance) || distance < 1e-5f) {
            return;
        }

        if (!AutoTargetFace.CastTurns(faceTarget, metadata.Data.Motions[motion].MotionProperty.FaceTarget,
                metadata.Data.AutoTargeting is not null, actor.Value.Metadata.Basic.RotationDisabled)) {
            return;
        }

        if (faceTarget == 3 && actor is FieldNpc npc) {
            Serilog.Log.ForContext<MovementState>().Verbose("Npc {NpcId} object {ObjectId} faceTarget 3 turn (skill {SkillId}) to {TargetId}", npc.Value.Id, npc.ObjectId, metadata.Id, target.ObjectId);
        }
        // faceTarget 1 and 3 turn outright (AiStandbyFace.FacesTarget); only the motion's own turn is bounded by the
        // skill's autoTargeting cone, and only that turn has one.
        if (!AiStandbyFace.FacesTarget(faceTarget)) {
            SkillMetadataAutoTargeting autoTargeting = metadata.Data.AutoTargeting!;
            if (!AutoTargetFace.Passes(offset, actor.Transform.FrontAxis, autoTargeting.MaxDegree, autoTargeting.MaxDistance, autoTargeting.MaxHeight)) {
                return;
            }

            distance = (float) Math.Sqrt(distance);
            offset *= (1 / distance);
        } else {
            distance = (float) Math.Sqrt(distance);
            offset *= (1 / distance);
        }

        actor.Transform.LookTo(offset);
    }

    // The level's own effects (skilldata <level><actionAdditional>, the data pack's level conditionSkill) go on when the
    // cast starts, once per cast, as a player's do (SkillHandler.CastStartEffects). The client loads the list into the
    // level (SkillLevelData m_vAdditional, skillleveldata.cpp:943-950) and only preloads its effects with the skill
    // (SkillDataTableCli, skilldatatablecli.cpp:186), for npc skills as for player ones; the server gives them. Skull
    // Crabby 21000058's 40050011 puts its +300% defense shell 50000419 on itself, Turka 23000132's 50101304, 50101307
    // and 50101308 their 50001093, 50004570 and 50001094. As for a player, the buffs held before the cast see it first
    // (ownerEvent 7, OnSkillCasted) and the cast's own do not: 60026071 puts on 60026071, which casts 60026072 on the
    // npc's next cast, not on this one.
    private void CastStartEffects(SkillRecord cast) {
        actor.Buffs.TriggerEvent(actor, actor, actor, EventConditionType.OnSkillCasted, skillId: cast.SkillId);
        actor.ApplyEffects(cast.Metadata.Data.Skills, actor, actor, EventConditionType.Activate, skillId: cast.SkillId, targets: [actor]);
    }

    // The log of the casts without keys (a test puts its own).
    internal static Serilog.ILogger NoRigLog = Serilog.Log.ForContext<MovementState>();
    // the models a cast without keys was logged for (once each)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> NoRigLogged = new(StringComparer.OrdinalIgnoreCase);

    private void SkillCast(NpcSkillCastTask task, int id, short level, long uid, byte motion) {
        if (CastTask != task) {
            CastTask?.Cancel();
        }

        if (!CanTransitionToState(ActorState.PcSkill)) {
            task.Cancel();

            return;
        }

        // A later motion that plays nothing ends the cast after the one before it, and is not sent.
        if (motion > 0 && actor.Field.SkillMetadata.TryGet(id, level, out SkillMetadata? chained) && SkillCastRules.MotionPlaysNothing(chained.Data.Motions, motion)) {
            task.Completed();

            return;
        }

        Velocity = new Vector3(0, 0, 0);
        castMoveLastTick = -1; // a dash cut short does not go on in this motion

        // The npc turns before the cast goes out: the cast and the control entry sent with it carry the new facing.
        if (actor.FixedOnCube) {
            // It keeps the cube's facing.
        } else if (task.FacePos != new Vector3(0, 0, 0)) {
            actor.Transform.LookTo(Vector3.Normalize(task.FacePos - actor.Position));
        } else if (actor.BattleState.Target is not null && actor.Field.SkillMetadata.TryGet(id, level, out SkillMetadata? metadata) && motion < metadata.Data.Motions.Length) {
            SkillCastFaceTarget(metadata, motion, actor.BattleState.Target, task.FaceTarget);
        }

        SkillRecord? cast = actor.CastSkill(id, level, uid, (int) actor.Field.FieldTick, motionPoint: motion);

        if (cast is null) {
            task.Cancel();

            return;
        }

        AnimationSequenceMetadata? sequence = null;
        SkillCastRules.CastStart start = SkillCastRules.StartOf(cast.Metadata.Data.Motions,
            () => actor.Animation.TryPlaySequence(cast.Motion.MotionProperty.SequenceName, cast.Motion.MotionProperty.SequenceSpeed, AnimationType.Skill, out sequence, skill: cast.Metadata,
                repeats: cast.Motion.MotionProperty.LoopCount),
            hasRig: actor.Animation.RigMetadata is not null);
        if (start == SkillCastRules.CastStart.Cancel) {
            task.Cancel();

            return;
        }

        CastTask = task;
        castSkill = cast;
        actor.Field.ForceZones.Add(actor, cast.Motion.MotionProperty, Environment.TickCount64);
        task.Cast = cast;

        if (motion == 0) {
            CastStartEffects(cast);
            if (task is { FaceTarget: 3, FaceTargetTick: > 0 } && task.FacePos == Vector3.Zero) {
                task.FaceTrackUntil = actor.Field.FieldTick + task.FaceTargetTick;
            }
        }

        if (start == SkillCastRules.CastStart.NoRig) {
            // No keys for the model: the motion stands in the skill state for SkillCastRules.NoRigMotionMs, then its
            // attacks go out as at its end key and the next motion starts or the cast ends (StateSkillCastUpdate).
            string model = actor.Value.Metadata.Model.Name ?? string.Empty;
            if (NoRigLogged.TryAdd(model, 0)) {
                NoRigLog.Warning("Npc {NpcId} model {Model} has no animation row: its casts fire their attacks without keys", actor.Value.Id, model);
            }
            task.NoRigEndTick = actor.Field.FieldTick + SkillCastRules.NoRigMotionMs;
        }

        if (start == SkillCastRules.CastStart.FireNow) {
            // No animation and no state: the first attack goes out with the cast.
            actor.SkillState.SkillCastAttack(cast, 0, CastTargets());
            task.Completed();

            return;
        }

        //if (faceTarget && actor.BattleState.Target is not null) {
        //    actor.Transform.LookTo(Vector3.Normalize(actor.BattleState.Target.Position - actor.Position));
        //}

        SetState(ActorState.PcSkill);

        stateSequence = sequence;
    }
}
