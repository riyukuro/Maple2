using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Util;
using System.Numerics;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public partial class MovementState {
    private enum WalkType {
        None,
        Direction,
        MoveTo,
        ToTarget,
        FromTarget,
    }

    private Vector3 walkDirection;
    private Vector3 walkTargetPosition;
    private float walkTargetDistance;
    // The actor a ToTarget walk follows: walkTargetPosition is where it stood when the path was last taken.
    private IActor? walkTarget;
    // Where the followed target stood when a new path to it last failed (off the navmesh): no new try until it moves
    // WalkTargetRepath from there.
    private Vector3? walkTargetMissed;
    private WalkType walkType = WalkType.None;
    private (Vector3 start, Vector3 end) walkSegment;
    private bool walkSegmentSet;
    private bool walkLookWhenDone = false;
    private AnimationSequenceMetadata? walkSequence = null;
    private float walkSpeed;
    private NpcTask? walkTask = null;
    private bool isFlying;

    private void UpdateMoveSpeed(float speed) {
        Stat moveSpeed = actor.Stats.Values[BasicAttribute.MovementSpeed];

        speedOverride = speed;
        Speed = speed == 0 ? (float) moveSpeed.Current / 100 : speed;
        Speed *= baseSpeed;
    }

    private void StartWalking(string sequence, NpcTask task, float baseOverride = 0) {
        sequence = sequence == "" ? "Run_A" : sequence;
        walkSegmentSet = false;

        emoteActionTask?.Cancel();

        bool isWalking = sequence.StartsWith("Walk_");

        baseSpeed = baseOverride > 0 ? baseOverride : isWalking ? actor.Value.Metadata.Action.WalkSpeed : actor.Value.Metadata.Action.RunSpeed;
        // The caller's UpdateMoveSpeed ran with the last walk's base speed: the speed is taken again with this one.
        UpdateMoveSpeed(speedOverride);
        walkSpeed = Speed;

        // The walk and run sequences play at the model's own rate, not scaled by the move speed: retail captures send 1
        // in 228,300 of 229,224 Walk_ entries (0 in the rest) and in all 94,877 Run_A entries. The client plays an entry's
        // speed from the start of a sequence (CNpc::ApplySyncBlock, CAnimationManager::PlayAnimation), so a move speed of
        // 120 played the walk 120 times over.
        if (actor.Animation.PlayingSequence?.Name == sequence || actor.Animation.TryPlaySequence(sequence, aniSpeed, AnimationType.Misc)) {
            stateSequence = actor.Animation.PlayingSequence;
            walkSequence = stateSequence;
            walkTask = task;

            SetState(ActorState.Walk);
        } else {
            task.Cancel();

            Idle();
        }
    }

    // The npc was put somewhere else under its walk (off a breakable that broke): the segment it was on is dropped,
    // so the next update asks the navigation again and the walk ends there when its path was cleared.
    public void DropWalkSegment() {
        walkSegmentSet = false;
        Velocity = Vector3.Zero;
    }

    // The field's navmesh was swapped (a design lab Start): the segment was a step on the old mesh and a target missed
    // there may be on the new one, so both are dropped and the next update asks the new navigation.
    public void NavMeshChanged() {
        DropWalkSegment();
        walkTargetMissed = null;
    }

    public bool IsMovingToTarget() {
        return State == ActorState.Walk && walkType switch {
            WalkType.MoveTo => true,
            WalkType.FromTarget => true,
            WalkType.ToTarget => true,
            _ => false,
        };
    }

    private void StateWalkDirectionUpdate(long tickCount, long tickDelta, float delta) {
        Vector3 newPosition = actor.Position + delta * Speed * walkDirection;

        actor.Navigation!.UpdatePosition(newPosition);

        Velocity = Speed * walkDirection;

        UpdateDebugMarker(actor.Position, debugNpc, tickCount);
        UpdateDebugMarker(actor.Navigation.GetAgentPosition(), debugAgent, tickCount);
    }

    // How far a followed target moves from the end of the npc's path before the path is taken again.
    private const float WalkTargetRepath = 100;

    // A walk to a target follows it: where a new segment is taken, a target that moved from the end of the path (by
    // WalkTargetRepath, or at all once the path has run out) and is still out of reach gets a new path to where it is.
    // KMS2 02000117: a mob chasing its target runs on to it (3 halts in 846 run entries). Before, the walk ended at the
    // point the target stood on when the trace began and the AI traced again: each leg ended with a stop the client
    // played (CNpc::ApplySyncBlock), so a chase went run, stand, run every half second.
    private void FollowWalkTarget(bool pathEnded) {
        if (walkType != WalkType.ToTarget || walkTarget is null || actor.Navigation is null) {
            return;
        }

        Vector3 targetPosition = walkTarget.Position;
        float moved = (targetPosition - walkTargetPosition).LengthSquared();
        // A chaser that took its path from afar picks its slot again once it comes near: the other mobs it keeps
        // apart from are only known near the target.
        bool comingNear = !chaseFromNear && ChaseSlot.Near(targetPosition, actor.Position, walkTargetDistance);
        if (!comingNear && moved < (pathEnded ? 1 : WalkTargetRepath * WalkTargetRepath)) {
            return;
        }
        if (!pathEnded && walkTargetMissed is { } missed && (targetPosition - missed).LengthSquared() < WalkTargetRepath * WalkTargetRepath) {
            return;
        }

        // In reach the walk goes on to its end, unless the target moved so far that the slot it heads for is out of
        // the reach (then it would walk on away from the target).
        float reach = walkTargetDistance + 10;
        bool staleSlot = chaseSlot is { } heading && (heading - targetPosition).LengthSquared() > walkTargetDistance * walkTargetDistance * 0.81f;
        if (!staleSlot && (targetPosition - actor.Position).LengthSquared() <= reach * reach) {
            return;
        }

        actor.Navigation.UpdatePosition();
        if (PathToChase(walkTarget, walkTargetDistance)) {
            walkTargetPosition = targetPosition;
            walkTargetMissed = null;
        } else {
            walkTargetMissed = targetPosition;
        }
    }

    // The slot a ToTarget walk heads for (ChaseSlot), null when it walks to the target's own point.
    private Vector3? chaseSlot;
    // Whether the chase's path was taken near the target (ChaseSlot.Near), where the other chasers are known.
    private bool chaseFromNear;
    private readonly List<ChaseSlot.Occupant> chaseOccupants = [];

    // Where this npc's chase of the target ends for the other mobs picking a slot: its slot while it runs to one, else
    // the point its walk enters the reach on the side it comes from. Null when it does not chase the target.
    public Vector3? ChasePointFor(IActor target) {
        if (State != ActorState.Walk || walkType != WalkType.ToTarget || walkTarget != target) {
            return null;
        }
        if (chaseSlot is { } slot) {
            return slot;
        }
        Vector3 targetPosition = target.Position;
        Vector3 from = actor.Position - targetPosition;
        float length = from.Length();
        return length <= walkTargetDistance || length < 1e-3f ? actor.Position : targetPosition + from * (walkTargetDistance / length);
    }

    // A chase that walks to its slot ends there (in reach, at the slot), not where its path enters the reach.
    private bool AtChaseSlot() {
        return chaseSlot is not { } slot || Vector2.DistanceSquared(new Vector2(actor.Position.X, actor.Position.Y), new Vector2(slot.X, slot.Y)) <= ChaseSlot.Arrived * ChaseSlot.Arrived;
    }

    // A path for a chase to within distance of the target: to a free slot around it (ChaseSlot) when other mobs stand
    // or close in near it, else (no slot, or no path to it) to the target's own point.
    private bool PathToChase(IActor target, float distance) {
        chaseSlot = null;
        chaseFromNear = ChaseSlot.Near(target.Position, actor.Position, distance);
        if (ChaseGoal(target, distance) is { } slot && actor.Navigation!.PathTo(slot)) {
            chaseSlot = slot;
            return true;
        }
        return actor.Navigation!.PathTo(target.Position);
    }

    // Only a battle chase takes a slot: a pet that follows its owner, or any walk to a target out of battle, walks to
    // the target as before.
    private Vector3? ChaseGoal(IActor target, float distance) {
        if (isFlying || actor is FieldPet || !actor.BattleState.InBattle || actor.Navigation is not { } navigation) {
            return null;
        }

        Vector3 targetPosition = target.Position;
        chaseOccupants.Clear();
        foreach ((int _, FieldNpc other) in actor.Field.Mobs) {
            if (other == actor || other == target || other.IsDead) {
                continue;
            }
            Vector3 point = other.MovementState.ChasePointFor(target) ?? other.Position;
            if (ChaseSlot.Near(targetPosition, point, distance)) {
                chaseOccupants.Add(new ChaseSlot.Occupant(new Vector2(point.X, point.Y), ChaseSlot.BodyRadius(other.Value.Metadata.Property.Capsule.Radius)));
            }
        }

        return ChaseSlot.Find(targetPosition, actor.Position, ChaseSlot.BodyRadius(actor.Value.Metadata.Property.Capsule.Radius), distance,
            chaseOccupants, navigation.StraightEnd);
    }

    private void StateWalkUpdate(long tickCount, long tickDelta) {
        if (actor.Navigation is null) {
            return;
        }

        if (IsStepJumping) {
            JumpUpdate(tickCount);
            if (IsJumping) {
                Velocity = Vector3.Zero;
                return;
            }
            // If the chase target was lost or combat began while the jump was in flight, stay at the landing
            // point so AiState / DoIdleBehavior processes the transition cleanly on the next tick.
            if ((walkType == WalkType.ToTarget && walkTarget != null && Maple2.Model.Validators.NpcTargetRules.ChaseEnds(walkTarget.ObjectId, actor.BattleState.TargetId))
                || (walkType == WalkType.MoveTo && walkTask?.Priority == NpcTaskPriority.IdleAction && actor.BattleState.InBattle)) {
                Velocity = Vector3.Zero;
                return;
            }
        } else if (IsJumping) {
            Velocity = Vector3.Zero;
            return;
        }

        UpdateMoveSpeed(speedOverride);

        float delta = (float) tickDelta / 1000;
        if (walkType == WalkType.Direction) {
            StateWalkDirectionUpdate(tickCount, tickDelta, delta);
            return;
        }

        // --- FLYING ADVANCE LOGIC ---
        // If isFlying, use direct advance
        if (walkSequence != null && isFlying) {
            Vector3 target = walkTargetPosition;
            (Vector3 newPos, bool reachedFlying) = actor.Navigation.FlyAdvance(actor.Position, target, Speed, delta);

            if (delta > 0) {
                Velocity = (newPos - actor.Position) / delta;
            }
            actor.Position = newPos;

            if (walkLookWhenDone && (target - actor.Position).LengthSquared() > 0) {
                actor.Transform.LookTo(Vector3.Normalize(target - actor.Position));
            }

            if (reachedFlying) {
                Velocity = Vector3.Zero;
                walkTask?.Completed();
            }
            return;
        }

        Vector3 offset = walkSegmentSet ? walkSegment.end - actor.Position : new Vector3(0, 0, 0);
        float distanceSquared = offset.LengthSquared();
        float tickDistance = delta * Speed;

        bool slotEnded = false;
        if (!walkSegmentSet || distanceSquared < tickDistance * tickDistance) {
            if (walkSegmentSet) {
                if (!TryCommitHomeMaidStep(walkSegment.end)) {
                    return;
                }

                tickDistance -= (float) Math.Sqrt(distanceSquared);
            }

            FollowWalkTarget(false);
            if (Speed > 0 && actor.Navigation.TryTakeStepJump(out Vector3 jumpFrom, out Vector3 jumpTo)) {
                StartStepJump(jumpFrom, jumpTo);
                return;
            }
            walkSegment = actor.Navigation.Advance(TimeSpan.FromSeconds(0.15), Speed, out walkSegmentSet);

            offset = walkSegmentSet ? walkSegment.end - actor.Position : new Vector3(0, 0, 0);
            distanceSquared = offset.LengthSquared();

            if ((!walkSegmentSet || distanceSquared == 0) && walkType == WalkType.ToTarget) {
                FollowWalkTarget(true);
                if (Speed > 0 && actor.Navigation.TryTakeStepJump(out jumpFrom, out jumpTo)) {
                    StartStepJump(jumpFrom, jumpTo);
                    return;
                }
                walkSegment = actor.Navigation.Advance(TimeSpan.FromSeconds(0.15), Speed, out walkSegmentSet);
                offset = walkSegmentSet ? walkSegment.end - actor.Position : new Vector3(0, 0, 0);
                distanceSquared = offset.LengthSquared();
            }

            // At the end of the path to its slot, in reach: the chase is done (it is not a missed walk). It ends below,
            // where a walk that comes into reach ends.
            slotEnded = (!walkSegmentSet || distanceSquared == 0) && walkType == WalkType.ToTarget && chaseSlot is not null && walkTarget is not null
                && (walkTarget.Position - actor.Position).LengthSquared() < walkTargetDistance * walkTargetDistance;

            if (!slotEnded && (!walkSegmentSet || distanceSquared == 0)) {
                Vector3 walkTargetOffset = walkTargetPosition - actor.Position;
                float walkTargetDistance = walkTargetOffset.LengthSquared();

                if (walkLookWhenDone && walkTargetDistance > 0) {
                    actor.Transform.LookTo(Vector3.Normalize(walkTargetOffset));
                }

                if (ShouldHoldChaseStop()) {
                    HoldStop();
                }

                walkTask?.Cancel();

                return;
            }

            if (slotEnded) {
                walkDirection = Vector3.Zero;
                tickDistance = 0;
            } else {
                float distance = (float) Math.Sqrt(distanceSquared);

                walkDirection = (1 / distance) * offset;
                tickDistance = Math.Min(tickDistance, distance);

                actor.Transform.LookTo(walkDirection);
            }
        }

        Velocity = Speed * walkDirection;
        if (!TryCommitHomeMaidStep(actor.Position + tickDistance * walkDirection)) {
            return;
        }

        // A walk to a target is judged by where the target is now.
        Vector3 targetOffset = (walkType == WalkType.ToTarget && walkTarget is not null ? walkTarget.Position : walkTargetPosition) - actor.Position;
        float targetDistance = targetOffset.LengthSquared();
        float travelDistance = Speed * delta;

        UpdateDebugMarker(actor.Position, debugNpc, tickCount);
        UpdateDebugMarker(walkTargetPosition, debugTarget, tickCount);
        UpdateDebugMarker(actor.Navigation.GetAgentPosition(), debugAgent, tickCount);

        bool reached;

        if (walkType == WalkType.MoveTo) {
            reached = targetDistance < travelDistance * travelDistance;
        } else if (walkType == WalkType.ToTarget) {
            reached = targetDistance < walkTargetDistance * walkTargetDistance && (slotEnded || AtChaseSlot());
        } else {
            reached = targetDistance >= walkTargetDistance * walkTargetDistance;
        }

        if (reached) {
            Velocity = new Vector3(0, 0, 0);

            if (walkLookWhenDone) {
                actor.Transform.LookTo(Vector3.Normalize(targetOffset));
            }

            if (ShouldHoldChaseStop()) {
                HoldStop();
            }

            walkTask?.Completed();
        }
    }

    // Hold the Attack_Idle_A stop for one battle interval when a battle chase/runaway finishes so a resumed Run_A,
    // turnaround, or immediate skill cast does not flash a sub-200 ms vel=0 stop block.
    private bool ShouldHoldChaseStop() =>
        actor.BattleState.InBattle && walkType is WalkType.ToTarget or WalkType.FromTarget;

    internal bool IsActiveWalk(NpcTask? task) => task is not null && ReferenceEquals(walkTask, task);

    private float? RemainingMoveToDistance(float maxDistance) {
        if (State != ActorState.Walk || walkType != WalkType.MoveTo || !actor.WillStopAtPatrolWaypoint) {
            return null;
        }
        if (isFlying || !walkSegmentSet || actor.Navigation is null) {
            return Vector3.Distance(actor.Position, walkTargetPosition);
        }
        return actor.Navigation.RemainingPathDistance(actor.Position, walkSegment.end, maxDistance)
            ?? Vector3.Distance(actor.Position, walkTargetPosition);
    }

    public void StateWalkEvent(string keyName) {
        switch (keyName) {
            case "end":
                if (State == ActorState.Walk) {
                    if (actor.Animation.TryPlaySequence(stateSequence!.Name, aniSpeed, AnimationType.Misc)) {
                        stateSequence = actor.Animation.PlayingSequence;
                    }

                    return;
                }
                walkTask?.Cancel();

                break;
            default:
                break;
        }
    }

    // Commits a home maid's next walk position only while it remains inside the active home plot and
    // on a walkable floor cell (lock-free cached snapshot). If the step would enter a newly placed
    // cube or step off a removed floor/shrunk plot, stops cleanly before the obstacle; if the maid's
    // current cell itself became unwalkable, relocates her to a walkable cell instead of clamping
    // into furniture. Non-maid npcs (including summoned pets) commit directly without home bounds.
    private bool TryCommitHomeMaidStep(Vector3 nextPosition) {
        if (actor.HomeWalkUid == 0 || actor.Field is not HomeFieldManager homeField || !homeField.TryGetWalkSpace(out int area, out int height, out var cubes)) {
            actor.Position = nextPosition;
            return true;
        }

        if (HomePlotWalkRules.IsWalkablePosition(nextPosition, area, height, cubes, actor.HomeWalkUid)) {
            actor.Position = nextPosition;
            return true;
        }

        if (!HomePlotWalkRules.IsWalkablePosition(actor.Position, area, height, cubes, actor.HomeWalkUid)) {
            actor.Position = HomePlotWalkRules.FindNearestWalkablePosition(actor.Position, actor.Origin, area, height, cubes, actor.HomeWalkUid);
        }
        Velocity = Vector3.Zero;
        actor.SendControl = true;
        walkTask?.Cancel();
        return false;
    }
}
