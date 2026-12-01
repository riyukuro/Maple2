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

        if (castSkill.Motion.AttackPoints.TryGetValue(keyName, out byte point)) {
            List<IActor> targets = CastTargets();

            if (point != 0xFF) {
                actor.SkillState.SkillCastAttack(castSkill, point, targets);
            } else {
                // motion has multiple attack points with the name
                point = 0;
                foreach (SkillMetadataAttack attack in castSkill.Motion.Attacks) {
                    if (attack.Point == keyName) {

                        actor.SkillState.SkillCastAttack(castSkill, point, targets);
                    }
                    ++point;
                }
            }
        }

        switch (keyName) {
            case "end":
                int motionCount = castSkill.Metadata.Data.Motions.Length;
                byte motion = castSkill.MotionPoint;

                if (CastTask is NpcSkillCastTask task && motion + 1 < motionCount) {
                    SkillCast(task, castSkill!.SkillId, castSkill!.Level, 0, (byte) (motion + 1));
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

            if (castMoveFinished) {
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
        // to another island.
        if (offset != Vector3.Zero) {
            actor.Navigation!.MoveStraight(newPosition, NpcControlRules.DASH_DROP);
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
        StateSkillCastMoveUpdate(tickCount, tickDelta, (float) tickDelta / 1000);
    }
}
