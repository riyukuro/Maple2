using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Model.Enum;
using Maple2.Server.Game.Model.Skill;
using Maple2.Server.Game.Util;
using Maple2.Tools.Extensions;
using static Maple2.Server.Game.Model.ActorStateComponent.TaskState;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public partial class MovementState {
    private readonly FieldNpc actor;

    public ActorState State { get; private set; } = ActorState.None;
    public float Speed { get; private set; }
    public Vector3 Velocity { get; private set; }
    private AnimationSequenceMetadata? stateSequence;
    private readonly NpcControlCadence controlCadence = new();
    private Vector3 lastPosition;
    private Vector3 cadenceVelocity;
    private int stuckTicks;
    private bool talking;
    private bool hasIdleA;
    private long lastTick;
    private float speedOverride;
    private float baseSpeed;
    private readonly float aniSpeed;

    #region Emote
    private NpcTask? emoteActionTask;
    #endregion

    public MovementState(FieldNpc actor) {
        this.actor = actor;

        hasIdleA = actor.Animation.RigMetadata?.Sequences?.ContainsKey("Idle_A") ?? false;
        aniSpeed = actor.Value.Metadata.Model.AniSpeed;

        SetState(ActorState.Spawn);

        debugNpc = InitDebugMarker(30000071, 2);
        debugTarget = InitDebugMarker(50300014, 6);
        debugAgent = InitDebugMarker(30000084, 3);
    }

    public NpcTask TryMoveDirection(Vector3 direction, bool isBattle, string sequence = "", float speed = 0) {
        walkTask?.Cancel();

        NpcTaskPriority priority = isBattle ? NpcTaskPriority.BattleWalk : NpcTaskPriority.IdleAction;

        return new NpcMoveDirectionTask(actor.TaskState, priority, this) {
            Direction = direction,
            Sequence = sequence,
            Speed = speed,
        };
    }

    public NpcTask TryMoveTo(Vector3 position, bool isBattle, string sequence = "", float speed = 0, bool lookAt = false, float baseSpeed = 0) {
        walkTask?.Cancel();

        NpcTaskPriority priority = isBattle ? NpcTaskPriority.BattleWalk : NpcTaskPriority.IdleAction;

        return new NpcMoveToTask(actor.TaskState, priority, this) {
            Position = position,
            Sequence = sequence,
            Speed = speed,
            BaseSpeed = baseSpeed,
            LookAt = lookAt,
        };
    }

    public NpcTask TryMoveAlongPath(IReadOnlyList<Vector3> worldPath, bool isBattle, string sequence = "", float speed = 0, bool lookAt = false, float baseSpeed = 0) {
        walkTask?.Cancel();

        NpcTaskPriority priority = isBattle ? NpcTaskPriority.BattleWalk : NpcTaskPriority.IdleAction;

        return new NpcMoveToTask(actor.TaskState, priority, this) {
            Position = worldPath[^1],
            WorldPath = worldPath,
            Sequence = sequence,
            Speed = speed,
            BaseSpeed = baseSpeed,
            LookAt = lookAt,
        };
    }

    public NpcTask TryFlyTo(Vector3 position, bool isBattle, string sequence = "", float speed = 0, bool lookAt = false, float baseSpeed = 0) {
        walkTask?.Cancel();

        NpcTaskPriority priority = isBattle ? NpcTaskPriority.BattleWalk : NpcTaskPriority.IdleAction;

        return new NpcFlyToTask(actor.TaskState, priority, this) {
            Position = position,
            Sequence = sequence,
            Speed = speed,
            BaseSpeed = baseSpeed,
            LookAt = lookAt,
        };
    }

    public NpcTask TryMoveTargetDistance(IActor target, float distance, bool isBattle, string sequence = "", float speed = 0, float baseSpeed = 0) {
        walkTask?.Cancel();

        NpcTaskPriority priority = isBattle ? NpcTaskPriority.BattleWalk : NpcTaskPriority.IdleAction;

        return new NpcMoveTargetDistanceTask(actor.TaskState, priority, this, target) {
            Distance = distance,
            Sequence = sequence,
            Speed = speed,
            BaseSpeed = baseSpeed,
        };
    }

    // Updates the base speed of an active walk (e.g. a summoned pet whose owner mounts or gains a speed buff mid-follow).
    public void UpdateWalkBaseSpeed(float baseOverride) {
        if (State == ActorState.Walk && baseOverride > 0 && float.IsFinite(baseOverride)) {
            baseSpeed = baseOverride;
        }
    }

    public NpcTask TryStandby(IActor? target, bool isIdle, string sequence = "", Vector3 facePos = default) {
        NpcTaskPriority priority = isIdle ? NpcTaskPriority.IdleAction : NpcTaskPriority.BattleStandby;

        return new NpcStandbyTask(actor.TaskState, this, sequence, priority, isIdle) {
            Target = target,
            FacePos = facePos,
        };
    }

    public NpcTask TryEmote(string sequenceName, bool isIdle, float duration = -1f) {
        NpcTaskPriority priority = isIdle ? NpcTaskPriority.Emote : NpcTaskPriority.BattleStandby;
        return new NpcEmoteTask(actor.TaskState, this, sequenceName, priority, isIdle, duration);
    }

    public NpcTask TryEmote(IReadOnlyList<string> sequenceNames, bool isIdle) {
        NpcTaskPriority priority = isIdle ? NpcTaskPriority.Emote : NpcTaskPriority.BattleStandby;
        return new NpcEmoteTask(actor.TaskState, this, sequenceNames, priority, isIdle);
    }

    public NpcTask TryTalk() {
        return new NpcTalkTask(actor.TaskState, this, NpcTaskPriority.Interrupt);
    }

    //public bool TryJumpTo(Vector3 position, float height) {
    //
    //}
    //
    //public bool TryStun() {
    //
    //}
    //
    //public bool TryKnockback(Vector3 direction, float height) {
    //
    //}


    public NpcTask TryCastSkill(int id, short level, int faceTarget, Vector3 facePos, long uid, int faceTargetTick = 0) {
        walkTask?.Cancel();
        emoteActionTask?.Cancel();

        return new NpcSkillCastTask(actor.TaskState, this, id, level, faceTarget, facePos, uid, faceTargetTick);
    }

    public NpcTask CleanupPatrolData(FieldPlayer player) {
        return new NpcCleanupPatrolDataTask(player, actor.TaskState, this);
    }

    // A monster that holds a stun buff stands in state 18 (gosStun) until the buff leaves: its cast, walk and
    // emote end, and the AI and its tasks wait (FieldNpc.Update). The cast gets no cancel packet (KMS2 sends none
    // for an npc). Chosen here: an npc that is spawning or in a jump arc is not stunned until that ends.
    public void SetStunned(bool stunned) {
        if (stunned == (State == ActorState.Stun)) {
            return;
        }
        if (!stunned) {
            Idle();
            return;
        }
        if (actor.IsDead || IsJumping || State is ActorState.Spawn or ActorState.Regen) {
            return;
        }

        CastTask?.Cancel();
        walkTask?.Cancel();
        emoteActionTask?.Cancel();
        Velocity = new Vector3(0, 0, 0);
        SetState(ActorState.Stun);
    }

    // After the npc's update threw (FieldManager.UpdateEach): the cast, walk and emote it was running are dropped,
    // so its next update starts fresh instead of finding the same half-done task. It is put back to idle only from a
    // state its own update would leave for idle anyway; a hit hold, stun, summon revive, spawn, regen or jump runs out
    // by its own rule (as SetStunned leaves them).
    public void ResetTasks() {
        CastTask?.Cancel();
        walkTask?.Cancel();
        emoteActionTask?.Cancel();
        Velocity = new Vector3(0, 0, 0);
        if (!IsJumping && State is not (ActorState.Hit or ActorState.Stun or ActorState.SummonRevive or ActorState.Spawn or ActorState.Regen)) {
            Idle();
        }
    }

    // A summoned pet whose owner lies dead stands in StateSummonRevive; the client plays its motion and sends
    // Revival 3 each time the state's 3000 ms run out (statesummon.cpp:787). Stun and hit come first.
    public void SetSummonRevive(bool on) {
        if (on == (State == ActorState.SummonRevive)) {
            return;
        }
        if (!on) {
            Idle();
            return;
        }
        if (actor.IsDead || IsJumping || State is ActorState.Spawn or ActorState.Regen or ActorState.Stun or ActorState.Hit) {
            return;
        }

        CastTask?.Cancel();
        walkTask?.Cancel();
        emoteActionTask?.Cancel();
        Velocity = new Vector3(0, 0, 0);
        SetState(ActorState.SummonRevive);
    }

    // The fields of the hit entry that has not gone out yet (FieldNpc.Update clears it once sent).
    public NpcControlRules.HitEntry? HitEntry { get; private set; }
    private long hitEndTick;
    // A push's slide: the server moves the npc from From to To over the push time, as the client draws it.
    private PushSlide? slide;

    private readonly record struct PushSlide(Vector3 From, Vector3 To, long StartTick, long EndTick) {
        public Vector3 Velocity => (To - From) / ((EndTick - StartTick) / 1000f);
    }
    private static readonly string[] HitSequences = ["Damg_A", "Damg_B"];

    public void HitSent() => HitEntry = null;

    // Damage lands on the attacker's thread (a session's skill packet), so a hit is only queued there and the
    // field thread applies it in the npc's next update, where the tasks, the sequence and the position are its own.
    private readonly NpcControlRules.PendingHits pendingHits = new();

    public void QueueHit(NpcControlRules.HitSource source, SkillMetadataAttack attack) => pendingHits.Add(source, attack);

    public void ApplyHits() => pendingHits.Apply(TryHit);

    // A damaging hit on a monster: see NpcControlRules.HitReacts. The npc plays Damg_A or Damg_B (KMS2 sends each
    // about as often), is moved by the attack's push and holds still for NpcControlRules.HitHold; its cast, walk
    // and emote end (no cancel packet, as for a stun). Chosen here: pushprob below 1 is rolled per hit, and an
    // npc in a jump arc or without the sequences is left alone (its cast goes on). The push runs straight over the
    // navmesh, steps down a ledge whose floor is within NpcControlRules.PushDrop below, and stops at the first wall
    // or other ledge. The npc's knockback (NpcControlRules.Knockback) scales the push. Field thread only: see QueueHit.
    private bool TryHit(NpcControlRules.HitSource source, SkillMetadataAttack attack) {
        MapType mapType = actor.Field.Metadata.Property.Type;
        SkillMetadataPush? push = SuperArmorRules.PushOn(attack.Damage.Push, mapType) is { } p
                                  && (p.Probability >= 1 || Random.Shared.NextSingle() < p.Probability) ? p : null;
        int armor = SuperArmorRules.Armor(State == ActorState.PcSkill ? castSkill?.Metadata.State : null,
            actor.Buffs.EnumerateBuffs().Where(buff => buff.Counted).Select(buff => buff.Metadata.Property), mapType);
        if (actor.IsDead || IsJumping || actor.Value.Metadata.Basic.Friendly != 0 || !NpcControlRules.HitReacts(attack.HitImmuneBreak,
                actor.Value.Metadata.Basic.HitImmune, actor.Value.Metadata.Basic.Class, push != null, State,
                SuperArmorRules.Holds(armor, attack, push))) {
            return false;
        }

        IReadOnlyDictionary<string, AnimationSequenceMetadata>? sequences = actor.Animation.RigMetadata?.Sequences;
        string[] names = HitSequences.Where(name => sequences != null && sequences.ContainsKey(name)).ToArray();
        if (names.Length == 0) {
            return false;
        }

        CastTask?.Cancel();
        walkTask?.Cancel();
        emoteActionTask?.Cancel();
        if (!actor.Animation.TryPlaySequence(names[Random.Shared.Next(names.Length)], aniSpeed, AnimationType.Misc)
            || actor.Animation.PlayingSequence is not { } sequence) {
            Idle();
            return false;
        }
        stateSequence = sequence;

        bool moved = false;
        float knockback = NpcControlRules.Knockback(actor.Value.Metadata.Push);
        if (push != null) {
            // A new push starts where the last one's slide has got to.
            if (slide != null) {
                slide = null;
                actor.Navigation?.UpdatePosition();
            }
            Vector3 from = actor.Position;
            Vector3 offset = NpcControlRules.PushOffset(push.Type, source, from, push.Distance) * knockback;
            moved = offset != default && actor.Navigation != null && actor.Navigation.MoveStraight(from + offset, NpcControlRules.PushDrop(push))
                    && Vector2.DistanceSquared(new Vector2(from.X, from.Y), new Vector2(actor.Position.X, actor.Position.Y)) > 1;
            // The push slides: the hit entry goes out where the npc stood, with the slide's velocity, and the next entry
            // where it ends (PushSlideUpdate). Retail sends the push hit at the start with the velocity: KMS2 40 of 40 push
            // hits, GMS2 1296 of 1381; the client places the npc at the entry's position and moves it by the velocity
            // until the next entry (CNpc::ApplySyncBlock), and its hit state only lifts it (StateHitNPC). Before, the
            // entry put the npc at the end with no velocity and it was drawn there at once. The velocity takes the npc
            // to the end in the push time; the retail entries' speeds vary (about 700 to 1400), so this one is chosen here.
            if (moved && push.Duration > 0) {
                slide = new PushSlide(from, actor.Position, actor.Field.FieldTick, actor.Field.FieldTick + (long) (push.Duration * 1000));
                actor.Position = from;
            }
        }

        HitEntry = NpcControlRules.Hit(sequence.Id, attack.Damage.HitDelay, push, moved, knockback);
        float getUp = HitEntry.Value.Down && sequences!.TryGetValue("Damg_C", out AnimationSequenceMetadata? down) ? down.Time : 0;
        hitEndTick = actor.Field.FieldTick + NpcControlRules.HitHold(sequence.Time, aniSpeed, HitEntry.Value.PushTime, HitEntry.Value.Delay, getUp);
        Velocity = slide?.Velocity ?? Vector3.Zero;
        SetState(ActorState.Hit);
        actor.SendControl = true;
        return true;
    }

    private void SetState(ActorState state) {
        if (actor.IsDead) {
            return;
        }

        if (State != state) {
            stuckTicks = 0;
        }
        State = state;
    }

    // A walk or emote task that pauses or ends while a cast runs leaves the state to the cast. The AI drops the chase it
    // queued under the cast (the walk ends in the queue, under the running cast), and going idle there plays the idle
    // sequence over the cast's: its end key never comes, the cast runs on with the npc standing idle and the AI waits on
    // it for good. Lennon (21900093) in Root of Darkness (52000076) stood so for the rest of the run, the trigger's
    // move_npc to 2002_C waiting under the cast.
    private void IdleUnlessCasting() {
        if (CastTask is { IsDone: false }) {
            return;
        }
        Idle();
    }

    private void Idle(string sequence = "") {
        bool setAttackIdle = false;

        if (sequence == string.Empty) {
            setAttackIdle = actor.BattleState.InBattle;
            sequence = setAttackIdle ? "Attack_Idle_A" : "Idle_A";
        }

        SetState(ActorState.Idle);

        if (hasIdleA) {
            if (actor.Animation.TryPlaySequence(sequence, aniSpeed, AnimationType.Misc)) {
                stateSequence = actor.Animation.PlayingSequence;
            } else if (!setAttackIdle && sequence != "Idle_A" && sequence != "Attack_Idle_A") {
                // A standby animation the npc does not have (one AI file serves several models) falls back to the
                // default idle instead of leaving the npc in its last sequence.
                Idle();
            } else if (setAttackIdle && actor.Animation.TryPlaySequence("Idle_A", aniSpeed, AnimationType.Misc)) {
                stateSequence = actor.Animation.PlayingSequence;
            }
        }
    }

    // A trigger's npc at an event spawn point stays in the spawn state, which the client runs with the point's
    // sequence (StateSpawn), for NpcControlRules.SpawnHold. The sequence plays here too when the model has it, so the
    // entries carry it. At the end one entry goes out as state 0 with sequence -1 on the same serial (SpawnEnding),
    // and the next update goes to idle.
    private long spawnEndTick;
    // Whether the npc's model has the point's sequence; the spawn entries carry -1 when it does not.
    public bool SpawnPlays { get; private set; }
    // The update that sends the entry ending the spawn state.
    public bool SpawnEnding { get; private set; }

    private void SpawnPointUpdate(string sequence) {
        if (spawnEndTick == 0) {
            float seconds = actor.Animation.RigMetadata?.Sequences?.TryGetValue(sequence, out AnimationSequenceMetadata? metadata) == true ? metadata.Time : 0;
            SpawnPlays = actor.Animation.TryPlaySequence(sequence, 1, AnimationType.Misc);
            if (SpawnPlays) {
                stateSequence = actor.Animation.PlayingSequence;
            }
            spawnEndTick = actor.Field.FieldTick + NpcControlRules.SpawnHold(SpawnPlays ? seconds : 0);
            actor.SendControl = true;
        } else if (SpawnEnding) {
            SpawnEnding = false;
            Idle();
            // The entry after the state 0 one goes out at once, not at the next periodic block: KMS2 sends the next
            // state within 0.1 s of a non-battle state 0 entry in 62% of 2,486 cases, GMS2 within 0.2 s in 96% of 6,809.
            actor.SendControl = true;
        } else if (actor.Field.FieldTick >= spawnEndTick) {
            SpawnEnding = true;
            actor.SendControl = true;
        }
    }

    public void StateRegenEvent(string keyName) {
        switch (keyName) {
            case "end":
                Idle();

                break;
            default:
                break;
        }
    }

    public void KeyframeEvent(string keyName) {
        switch (State) {
            case ActorState.Regen:
                StateRegenEvent(keyName);
                break;
            case ActorState.Walk:
                StateWalkEvent(keyName);
                break;
            case ActorState.PcSkill:
                StateSkillEvent(keyName);
                break;
            case ActorState.Idle:
            case ActorState.Emotion:
            case ActorState.EmotionIdle:
                StateEmoteEvent(keyName);
                break;
            default:
                break;
        }
    }

    public void Update(long tickCount) {
        if (State == ActorState.Spawn && actor.SpawnPointSequence is { } spawnSequence) {
            SpawnPointUpdate(spawnSequence);
        } else if (State == ActorState.Hit) {
            if (tickCount >= hitEndTick) {
                Idle();
            }
        } else if (State is not (ActorState.Stun or ActorState.SummonRevive) && actor.Animation.PlayingSequence != stateSequence) {
            // A cast whose sequence stopped playing gets no more keys: it ends here (its task goes idle) instead of
            // running on under the idle sequence with the AI waiting on it.
            if (State == ActorState.PcSkill && CastTask is { IsDone: false } cast) {
                cast.Cancel();
            }
            if (actor.Animation.PlayingSequence != stateSequence) {
                Idle();
            }
        }

        Velocity = new Vector3(0, 0, 0);

        if (actor.IsDead) {
            // The client lands a dead npc at the end of its arc.
            JumpUpdate(tickCount);
            return;
        }

        long tickDelta = Math.Min(lastTick == 0 ? 0 : tickCount - lastTick, 200);

        PushSlideUpdate(tickCount);

        RemoveDebugMarker(debugNpc, tickCount);
        RemoveDebugMarker(debugTarget, tickCount);
        RemoveDebugMarker(debugAgent, tickCount);

        switch (State) {
            case ActorState.Walk:
                StateWalkUpdate(tickCount, tickDelta);
                break;
            case ActorState.Spawn when actor.SpawnPointSequence != null:
                break;
            case ActorState.Spawn:
                if (actor.Animation.TryPlaySequence("Regen_A", aniSpeed, AnimationType.Misc)) {
                    SetState(ActorState.Regen);

                    stateSequence = actor.Animation.PlayingSequence;
                } else {
                    Idle();
                }
                break;
            case ActorState.PcSkill:
                StateSkillCastUpdate(tickCount, tickDelta);
                break;
            case ActorState.Idle:
            case ActorState.Emotion:
            case ActorState.EmotionIdle:
                EmoteStateUpdate(tickCount, tickDelta);
                break;
            default:
                break;
        }

        // After the state's own move, so a cast move of the in-air skill does not pull the npc off the arc.
        JumpUpdate(tickCount);

        lastTick = tickCount;

        UpdateControl(tickDelta);
    }

    // A push's slide goes on whatever the state (a stun taken during it), at the slide's velocity; at its end the npc
    // stands at the push's end on the navmesh and an entry goes out there with no velocity (KMS2 sends it 0.1 to 0.2 s
    // after the hit, as state 0, sequence -1).
    private void PushSlideUpdate(long tickCount) {
        if (slide is not { } push) {
            return;
        }
        if (tickCount < push.EndTick) {
            actor.Position = Vector3.Lerp(push.From, push.To, Math.Max(0, tickCount - push.StartTick) / (float) (push.EndTick - push.StartTick));
            Velocity = push.Velocity;
            return;
        }
        slide = null;
        if (actor.Navigation?.UpdatePosition(push.To) != true) {
            actor.Position = push.To;
        }
        Velocity = Vector3.Zero;
        actor.SendControl = true;
    }

    // A place the npc is put at (a trigger's move, a teleport, a reset) ends a running push slide there.
    public void EndSlide() {
        if (slide == null) {
            return;
        }
        slide = null;
        Velocity = Vector3.Zero;
    }

    private void UpdateControl(long tickDelta) {
        // Require two consecutive low-delta ticks before zeroing velocity when already moving so a single navmesh
        // seam tick during a skill dash or walk does not emit a spurious vel=0 stop blip, without emitting a fake
        // moving block into a wall from a standing start.
        // A slide's first entry goes out before the npc moved.
        Vector3 reported = slide != null ? Velocity : NpcControlCadence.ReportedVelocity(Velocity, actor.Position, lastPosition, tickDelta);
        if (Velocity != Vector3.Zero && reported == Vector3.Zero) {
            if (!controlCadence.SentMoving || ++stuckTicks >= 2) {
                Velocity = Vector3.Zero;
            }
        } else {
            stuckTicks = 0;
            Velocity = reported;
        }
        lastPosition = actor.Position;
        cadenceVelocity = Velocity;

        var frame = new NpcControlFrame(actor.Field.FieldTick, actor.Position, cadenceVelocity, actor.Transform.FrontAxis,
            State, Speed, castSkill, actor.BattleState.InBattle, talking, IsJumping,
            actor.Value.IsBoss, actor.Value.Metadata.Basic.Friendly != 0);
        actor.SendControl |= controlCadence.Due(frame);

        if (cadenceVelocity != Vector3.Zero) {
            long intervalMs = NpcControlCadence.IntervalMs(frame);
            if (RemainingMoveToDistance(cadenceVelocity.Length() * (intervalMs / 1000f)) is { } remaining) {
                Velocity = NpcControlCadence.ClampArrivalVelocity(cadenceVelocity, remaining, intervalMs);
            }
        }
    }

    // A chase walk the AI cut at its node's limit, or a patrol leg ended at a waypoint the npc walks on from: until
    // this tick a stop of the npc is not sent (HoldsStop).
    private long stopHeldUntil;
    // A hold was taken since the last control block went out: a second one does not push the stop back again.
    private bool stopHoldTaken;

    // The AI cut a chase at its trace's limit and goes on to the next node (a short standby, then the next trace of
    // the same target), or a patrol leg ended where the next leg starts at once. The stop is held for one battle
    // period: the client keeps drawing the move, and a move that goes on before then never shows a stop.
    // One hold per block sent: legs that each end on the update they start (a patrol loop of one waypoint, or of
    // waypoints on one spot) would otherwise renew it on every update, and the stop would never go out while the
    // client moves the npc on by the last block's velocity.
    public void HoldStop() {
        if (stopHoldTaken) {
            return;
        }
        stopHoldTaken = true;
        stopHeldUntil = actor.Field.FieldTick + NpcControlCadence.BattleIntervalMs;
    }

    // Releases a held stop so an immediate state change (such as a pet warp) broadcasts NpcControl on the same tick.
    public void ReleaseStopHold() {
        stopHeldUntil = 0;
        stopHoldTaken = false;
    }

    // True while the stop of a cut chase is held: the npc stands (idle, or the next walk set but not yet moved: its
    // velocity comes with the next movement update), the last block had it moving and the period has not run out.
    // Any other state (a cast, a hit, a stun) or a move goes out as usual.
    public bool HoldsStop(long tickCount) {
        return tickCount < stopHeldUntil && State is ActorState.Idle or ActorState.Walk && Velocity == Vector3.Zero
            && controlCadence.SentMoving;
    }

    /// <summary>
    /// Called when this npc's control block went out.
    /// </summary>
    public void ControlSent() {
        stopHoldTaken = false;
        controlCadence.Sent(actor.Field.FieldTick, actor.Position, cadenceVelocity, castSkill, State, actor.Transform.FrontAxis);
    }

    private bool CanTransitionToState(ActorState state) {
        switch (State) {
            case ActorState.Idle:
                return state switch {
                    ActorState.Walk => true,
                    ActorState.PcSkill => true,
                    ActorState.Warp => true,
                    ActorState.Emotion => true,
                    ActorState.EmotionIdle => true,
                    ActorState.Talk => true,
                    _ => false,
                };
            case ActorState.Walk:
                return state switch {
                    ActorState.Idle => true,
                    ActorState.Walk => true,
                    ActorState.PcSkill => true,
                    ActorState.Emotion => true,
                    ActorState.EmotionIdle => true,
                    ActorState.Talk => true,
                    _ => false,
                };
            case ActorState.PcSkill:
                return state switch {
                    ActorState.Idle => true,
                    ActorState.PcSkill => true,
                    _ => false,
                };
            case ActorState.Emotion:
                return state switch {
                    ActorState.Idle => true,
                    ActorState.Walk => true,
                    ActorState.EmotionIdle => true,
                    ActorState.Talk => true,
                    _ => false,
                };
            case ActorState.EmotionIdle:
                return state switch {
                    ActorState.Idle => true,
                    ActorState.Walk => true,
                    ActorState.Emotion => true,
                    ActorState.Talk => true,
                    _ => false,
                };
            case ActorState.Talk:
                return state switch {
                    ActorState.Idle => true,
                    ActorState.Talk => true,
                    _ => false,
                };
            default:
                return false;
        }
    }
}
