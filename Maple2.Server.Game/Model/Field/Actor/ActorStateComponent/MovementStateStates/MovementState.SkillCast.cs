using Maple2.Model.Metadata;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using System.Numerics;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public partial class MovementState {
    private SkillRecord? castSkill = null;

    // A motion's movedistance moves the caster along its facing turned by the motion's moveangle about the up axis: the
    // client turns the motion's direction by MakeZRotation(moveangle) before it moves (CMotionController::vfunc_5
    // @0x141488080, CArcMotionController::vfunc_2 @0x141488520, moveangle read into SkillMotionData +0xb4). Retail
    // GMS2: Orde 29000218's 49301532 (moveangle 180, movedistance 450) moved it 449 units straight back from its
    // facing, 49301533 (135, 250) 248 units at 134.9 degrees counter-clockwise from it.
    public static Vector3 CastMoveDirection(Vector3 front, float moveAngle) {
        if (moveAngle == 0) {
            return front;
        }
        return Vector3.Transform(front, Matrix4x4.CreateRotationZ(moveAngle * MathF.PI / 180f));
    }
    public NpcTask? CastTask { get; private set; } = null;
    private Vector3 castMoveOffset;
    private string castMoveStartKeyframe = string.Empty;
    private string castMoveEndKeyframe = string.Empty;
    private float castMoveLastTick = -1;
    private bool castMoveFinished;

    public void StateSkillEvent(string keyName) {
        if (castSkill is null) {
            CastTask?.Cancel();

            return;
        }

        actor.AppendDebugMessage("Skill Keyframe: " + keyName);

        if (actor.Animation.PlayingSequence is not null) {
            actor.AppendDebugMessage(actor.Animation.PlayingSequence.Name);
        }

        List<IActor>? targets = null;
        foreach (byte attack in AttacksAtKey(castSkill.Motion, actor.Animation.PlayingSequence, keyName)) {
            targets ??= CastTargets();
            actor.SkillState.SkillCastAttack(castSkill, attack, targets);
        }

        switch (keyName) {
            case "end":
                if (CastTask is NpcSkillCastTask task) {
                    if (!WaitsAfterEnd(task, castSkill)) {
                        NextMotion(task, castSkill);
                    }
                    return;
                }

                CastTask?.Completed();

                break;
            case "move0":
                float moveDistance = castSkill.Motion.MotionProperty.MoveDistance;

                if (moveDistance == 0) {
                    return;
                }

                castMoveLastTick = 0;
                castMoveOffset = moveDistance * CastMoveDirection(actor.Transform.FrontAxis, castSkill.Motion.MotionProperty.MoveAngle);
                castMoveStartKeyframe = "move0";
                castMoveEndKeyframe = "move1";
                castMoveFinished = false;
                break;
            case "move1":
                if (castMoveLastTick == -1) {
                    return;
                }
                castMoveFinished = true;
                break;
            default:
                break;
        }
    }

    // The time of one pass of a loopCount on a sequence without a loop.
    public const int END_PASS_MS = 100;

    // Whether the motion goes on after its sequence's end key:
    // - A dash whose move1 key comes after the end key runs to move1. The client takes the dash's time from move0 to
    //   move1 whatever the end key says (StateSkill::TextKeyEvent, stateskill.cpp:962-972). Retail: Dr. Pippy
    //   24000615's 60048011 (Attack_02_Y, end 0.8 s, move1 1.447 s) moved its full 650 units and was followed after
    //   1.50 s. A dash whose move1 comes with the end key makes its last step in the same update.
    // - A loopCount on a sequence without loopstart and loopend takes END_PASS_MS for each pass, and each one fires the
    //   motion's attacks again. Retail: Asimov 29000278's 70000561 (loopCount 30, end 0.333 s) hit 31 times, 0.1 s
    //   apart, and was followed after 3.41 s; Mason 24120001's 60200007 (loopCount 1, p0 0.95 s, end 1 s) hit twice and
    //   was followed after 1.13 s.
    private bool WaitsAfterEnd(NpcSkillCastTask task, SkillRecord cast) {
        if (task.AfterEnd) {
            return true;
        }
        SkillMetadataMotionProperty motion = cast.Motion.MotionProperty;
        if (motion.LoopCount > 0 && actor.Animation.Current is { Repeat.end: 0 }) {
            task.EndPasses = motion.LoopCount;
            task.NextEndPassTick = actor.Field.FieldTick + END_PASS_MS;
        } else {
            task.EndPasses = 0;
        }
        task.AfterEnd = task.EndPasses > 0 || DashRuns;
        return task.AfterEnd;
    }

    private bool DashRuns => castMoveLastTick is >= 0 and < 1;

    // The rest of a motion after its end key: its passes that are due, then the next motion once the dash is over too.
    private void AfterEndUpdate(long tickCount) {
        if (castSkill is not { } cast || CastTask is not NpcSkillCastTask { AfterEnd: true } task) {
            return;
        }
        while (task.EndPasses > 0 && tickCount >= task.NextEndPassTick) {
            task.EndPasses--;
            task.NextEndPassTick += END_PASS_MS;
            List<IActor> targets = CastTargets();
            for (byte attack = 0; attack < cast.Motion.Attacks.Length; attack++) {
                actor.SkillState.SkillCastAttack(cast, attack, targets);
                if (CastTask != task) {
                    return; // an attack ended the cast (the npc died, ...)
                }
            }
        }
        if (task.EndPasses > 0 || DashRuns) {
            return;
        }
        task.AfterEnd = false;
        NextMotion(task, cast);
    }

    // The motion is over: the skill's next one starts, or the cast ends.
    private void NextMotion(NpcSkillCastTask task, SkillRecord cast) {
        if (cast.MotionPoint + 1 < cast.Metadata.Data.Motions.Length) {
            SkillCast(task, cast.SkillId, cast.Level, 0, (byte) (cast.MotionPoint + 1));
            return;
        }
        task.Completed();
    }

    // The attacks of the motion that fire at a key of its sequence, by their place in the motion: the attack named by
    // the key (each of them when the motion names the point more than once). An attack whose point the sequence has no
    // key for fires at the sequence's end key, before the next motion starts. The client's npc never searches its own
    // hits (the server sends them) and its player cast fires an attack only on a text key named like its point
    // (StateSkill::TextKeyEvent, stateskill.cpp:980-987), so the data has npc motions whose point never comes: Alvanos
    // 21421218's grab 40600128 plays Attack_02_F of 23000085_B_Mevidic, whose keys are emo_skill and end only. Retail
    // GMS2 hit with it at the end key: motion 0 (Attack_01_F, end 1.2 s) damaged 1.255 s after its use and motion 1
    // (Attack_02_F, end 0.7 s) 0.671 s after its own, each damage going out with the next motion's use; Venom Spirit's
    // 40600306 motion 0 (Attack_01_A, end 1.5 s, no p0 key) damaged 1.481 s and 1.558 s after its use.
    // A key at or after the end key counts as none: the end key starts the next motion (or ends the cast) first, so the
    // key never comes in this motion (KR: 29 npc motions, e.g. Barkhant 23000068's 50101114 p0 at 0.5 s with the end
    // at 0.27 s, DevilHugeBlue's 50100405 p99 at 2.2 s after the end at 2 s). Chosen here: such a point fires at the
    // end key as a keyless one does, and not at its own key.
    public static IEnumerable<byte> AttacksAtKey(SkillMetadataMotion motion, AnimationSequenceMetadata? sequence, string keyName) {
        if (keyName == "end" || sequence is null || !KeyedOnlyFromEnd(sequence, keyName)) {
            foreach (byte attack in AttacksNamed(motion, keyName)) {
                yield return attack;
            }
        }
        if (keyName != "end") {
            yield break;
        }
        foreach (string point in motion.AttackPoints.Keys) {
            if (point == "end" || sequence is null || KeyedBeforeEnd(sequence, point)) {
                continue;
            }
            foreach (byte attack in AttacksNamed(motion, point)) {
                yield return attack;
            }
        }
    }

    private static float EndTime(AnimationSequenceMetadata sequence) {
        float end = float.MaxValue;
        foreach (AnimationKey key in sequence.Keys) {
            if (key.Name == "end") {
                end = Math.Min(end, key.Time);
            }
        }
        return end;
    }

    private static bool KeyedBeforeEnd(AnimationSequenceMetadata sequence, string point) {
        float end = EndTime(sequence);
        return sequence.Keys.Exists(key => key.Name == point && key.Time < end);
    }

    // The sequence has keys of the name, none of them before the end key: its point fired at the end key already.
    private static bool KeyedOnlyFromEnd(AnimationSequenceMetadata sequence, string point) =>
        sequence.Keys.Exists(key => key.Name == point) && !KeyedBeforeEnd(sequence, point);

    private static IEnumerable<byte> AttacksNamed(SkillMetadataMotion motion, string point) {
        if (!motion.AttackPoints.TryGetValue(point, out byte index)) {
            yield break;
        }
        if (index != 0xFF) {
            yield return index;
            yield break;
        }
        // The motion has several attack points of the name.
        for (int i = 0; i < motion.Attacks.Length; i++) {
            if (motion.Attacks[i].Point == point) {
                yield return (byte) i;
            }
        }
    }

    private List<IActor> CastTargets() {
        var targets = new List<IActor>();

        // TODO: change BattleState to track a list of targets for multi projectile skills & use that instead
        if (actor.BattleState.Target is not null) {
            targets.Add(actor.BattleState.Target);
        }
        return targets;
    }

    private void StateSkillCastMoveUpdate(long tickCount, long tickDelta, float delta) {
        if (castMoveLastTick == -1) {
            return;
        }

        Vector3 newPosition;
        Vector3 offset;
        float castMoveTick = 0;

        if (castMoveLastTick >= 1) {
            newPosition = actor.Position;
            offset = new Vector3(0, 0, 0);
            Velocity = new Vector3(0, 0, 0);

            castMoveLastTick = -1;
        } else {
            castMoveTick = actor.Animation.GetSequenceSegmentTime(castMoveStartKeyframe, castMoveEndKeyframe);

            // Behind the last step: the motion's loop went back to a loopstart past move0, which does not start the
            // dash again (the client arms it again only when move0 lies in the loop, StateSkill @0x1417f1a90). The dash
            // ends there, a full movedistance from its start: going on from the lower time would pull the npc back.
            if (castMoveFinished || castMoveTick != -1 && castMoveTick < castMoveLastTick) {
                castMoveTick = 1;
            }

            if (castMoveTick == -1) {
                castMoveLastTick = -1;

                return;
            }

            newPosition = (castMoveTick - castMoveLastTick) * castMoveOffset + actor.Position;
            offset = newPosition - actor.Position;

            castMoveLastTick = castMoveTick;
        }

        // When the client's probe finds the dash blocked its motion controller ends the whole motion (duration and
        // distance zeroed, motioncontroller.cpp:293-325), so a dash stops at the first block: a straight move over the
        // navmesh ends at the first wall, or at a ledge with no floor within DASH_DROP below, and never hops a gap
        // to another island. The client's probe is the player's, who climbs back by jumping; an npc steps down only to
        // a floor it can walk back up from, so a dash off a cliff edge never leaves it in a valley out of its targets'
        // reach (mustGetBack).
        if (offset != Vector3.Zero) {
            actor.Navigation!.MoveStraight(newPosition, NpcControlRules.DASH_DROP, mustGetBack: true);
        }

        float timeStep = 0;

        if (delta != 0) {
            timeStep = 1 / delta;
        }

        Velocity = timeStep * offset;

        UpdateDebugMarker(actor.Position, debugNpc, tickCount);
        UpdateDebugMarker(actor.Navigation!.GetAgentPosition(), debugAgent, tickCount);
    }

    private void StateSkillCastUpdate(long tickCount, long tickDelta) {
        FaceTrackUpdate();
        StateSkillCastMoveUpdate(tickCount, tickDelta, (float) tickDelta / 1000);
        AfterEndUpdate(tickCount);
        NoRigMotionUpdate(tickCount);
    }

    // A motion of a model with no animation row (SkillCastRules.CastStart.NoRig) ends when its time is up: its attacks
    // fire as a keyless point fires at the end key, then the next motion starts or the cast ends.
    private void NoRigMotionUpdate(long tickCount) {
        if (castSkill is null || CastTask is not NpcSkillCastTask { NoRigEndTick: > 0 } task || tickCount < task.NoRigEndTick) {
            return;
        }
        task.NoRigEndTick = 0;
        SkillRecord cast = castSkill;
        List<IActor> targets = CastTargets();
        foreach (byte attack in SkillCastRules.KeylessAttacks(cast.Motion)) {
            actor.SkillState.SkillCastAttack(cast, attack, targets);
        }
        if (CastTask != task) {
            return; // an attack ended the cast (the npc died, ...)
        }
        NextMotion(task, cast);
    }

    // faceTarget 3 with a faceTargetTick: the casting npc keeps facing its battle target until the tick runs out
    // (NpcSkillCastTask.FaceTrackUntil). The turn goes out in the next NpcControl block (NpcControlCadence sends one
    // every 200 ms while the npc casts); the client takes each block's rotation as the npc's target yaw
    // (CNpc::ApplySyncBlock SetTargetYaw, unit_14108e1e0_npcactorandvibrate.cpp:883), so the npc turns there too.
    private void FaceTrackUpdate() {
        if (actor.FixedOnCube || CastTask is not NpcSkillCastTask { FaceTrackUntil: > 0 } task || actor.Field.FieldTick >= task.FaceTrackUntil
            || actor.BattleState.Target is not { IsDead: false } target
            || AiStandbyFace.Direction(actor.Position, target.Position) is not { } direction) {
            return;
        }
        actor.Transform.LookTo(direction);
    }
}
