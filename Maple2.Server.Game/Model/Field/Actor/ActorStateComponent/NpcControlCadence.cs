using System.Numerics;
using Maple2.Model.Enum;

namespace Maple2.Server.Game.Model.ActorStateComponent;

/// <summary>
/// What an npc looks like on one server tick, as far as its control block is concerned.
/// </summary>
public readonly record struct NpcControlFrame(
    long Tick,
    Vector3 Position,
    Vector3 Velocity,
    Vector3 Facing,
    ActorState State,
    float Speed,
    object? Skill,
    bool InBattle,
    bool Talking,
    bool Jumping = false,
    bool IsBoss = false,
    bool IsFriendly = false);

/// <summary>
/// Decides on which ticks an npc's control block (NpcControl) goes out.
/// The client draws an npc on a straight line from its last block (position + velocity * time, CNpc::ApplySyncBlock),
/// so a block is needed when that line goes wrong, and otherwise only now and then:
/// <list type="bullet">
/// <item>at once when the npc starts or stops moving, turns or changes speed while moving, turns while standing, is
/// moved off the drawn line (knockback, warp, a stuck walk), changes state (stun, hit end, spawn end), or starts a
/// skill or skill motion;</item>
/// <item>else every <see cref="TalkIntervalMs"/> while a player talks to it, every <see cref="BattleIntervalMs"/>
/// in battle, for bosses, while spawning and while casting, every <see cref="FriendlyMoveIntervalMs"/> while a
/// friendly npc moves, and every <see cref="IdleIntervalMs"/> otherwise.</item>
/// </list>
/// A change of animation while standing waits for the next periodic block. While the npc flies an AI jump the client
/// does not place it from these blocks, so only the period applies until it lands.
/// </summary>
public sealed class NpcControlCadence {
    public const long IdleIntervalMs = 400;
    public const long FriendlyMoveIntervalMs = 300;
    public const long BattleIntervalMs = 200;
    public const long DeadIntervalMs = 200;
    public const long TalkIntervalMs = 100;
    // Off the drawn line by more than this many units along the floor, or this many in height: send.
    public const float DriftTolerance = 12f;
    public const float HeightTolerance = 5f;
    // Turn of more than 3 degrees, or speed change of more than 3%, while moving: send.
    private const float TurnCosine = 0.99863f;
    // Turn of more than 5 degrees while standing: send promptly.
    private const float StandingTurnCosine = 0.99619f;
    private const float SpeedTolerance = 0.03f;
    // Floor for arrival-clamped wire velocity so Vector3S rounding stays non-zero while still moving.
    private const float MinArrivalSpeed = 2f;

    private bool hasSent;
    private long sentTick;
    private Vector3 sentPosition;
    private Vector3 sentVelocity;
    private Vector3 sentFacing;
    private object? sentSkill;
    private ActorState sentState;

    /// <summary>
    /// The last block went out with the npc moving.
    /// </summary>
    public bool SentMoving => hasSent && sentVelocity != Vector3.Zero;

    /// <summary>
    /// The velocity the block reports: zero when the npc got less than a quarter of the way it should have this tick.
    /// </summary>
    public static Vector3 ReportedVelocity(Vector3 velocity, Vector3 position, Vector3 previousPosition, long tickDelta) {
        if (velocity == Vector3.Zero || tickDelta <= 0) {
            return velocity;
        }
        float expected = velocity.Length() * tickDelta / 1000f;
        if (Vector3.DistanceSquared(position, previousPosition) < 0.0625f * expected * expected) {
            return Vector3.Zero;
        }
        return velocity;
    }

    /// <summary>
    /// Clamps the wire velocity on the last moving block before a stop to remainingDistance / sendInterval so the
    /// client does not dead-reckon past the stopping point and snap back (KMS2/GMS2 final-block p50 ~0.5 of walk speed).
    /// </summary>
    public static Vector3 ClampArrivalVelocity(Vector3 velocity, float remainingDistance, long intervalMs) {
        if (velocity == Vector3.Zero || intervalMs <= 0 || !float.IsFinite(remainingDistance) || remainingDistance < 0) {
            return velocity;
        }
        float speed = velocity.Length();
        float intervalSec = intervalMs / 1000f;
        if (speed <= 0 || remainingDistance >= speed * intervalSec) {
            return velocity;
        }
        float clampedSpeed = Math.Min(speed, Math.Max(remainingDistance / intervalSec, MinArrivalSpeed));
        return velocity * (clampedSpeed / speed);
    }

    public static long IntervalMs(in NpcControlFrame frame) {
        if (frame.Talking) {
            return TalkIntervalMs;
        }
        if (frame.InBattle || frame.IsBoss || frame.State is ActorState.Spawn or ActorState.Regen or ActorState.PcSkill) {
            return BattleIntervalMs;
        }
        if (frame.IsFriendly && frame.Velocity != Vector3.Zero) {
            return FriendlyMoveIntervalMs;
        }
        return IdleIntervalMs;
    }

    /// <summary>
    /// True when a block is due on this tick.
    /// </summary>
    public bool Due(in NpcControlFrame frame) {
        if (!hasSent) {
            return true;
        }

        bool moving = frame.Velocity != Vector3.Zero;
        if (moving != (sentVelocity != Vector3.Zero)) {
            return true;
        }
        if (frame.Skill != sentSkill || frame.State != sentState) {
            return true;
        }

        long elapsed = frame.Tick - sentTick;
        if (frame.Jumping) {
            return elapsed >= IntervalMs(frame);
        }
        if (moving && VelocityChanged(sentVelocity, frame.Velocity)) {
            return true;
        }
        if (!moving && FacingChanged(sentFacing, frame.Facing)) {
            return true;
        }

        Vector3 drawn = sentPosition + sentVelocity * (elapsed / 1000f);
        Vector3 off = frame.Position - drawn;
        if (off.X * off.X + off.Y * off.Y > DriftTolerance * DriftTolerance || MathF.Abs(off.Z) > HeightTolerance) {
            return true;
        }

        return elapsed >= IntervalMs(frame);
    }

    /// <summary>
    /// A block went out on this tick with these values.
    /// </summary>
    public void Sent(long tick, Vector3 position, Vector3 velocity, object? skill, ActorState state, Vector3 facing = default) {
        hasSent = true;
        sentTick = tick;
        sentPosition = position;
        sentVelocity = velocity;
        sentFacing = facing;
        sentSkill = skill;
        sentState = state;
    }

    private static bool FacingChanged(Vector3 sent, Vector3 now) {
        var sentFlat = new Vector2(sent.X, sent.Y);
        var nowFlat = new Vector2(now.X, now.Y);
        float sentLength = sentFlat.Length();
        float nowLength = nowFlat.Length();
        if (sentLength < 1e-3f || nowLength < 1e-3f) {
            return false;
        }
        return Vector2.Dot(sentFlat, nowFlat) < StandingTurnCosine * sentLength * nowLength;
    }

    private static bool VelocityChanged(Vector3 sent, Vector3 now) {
        float sentSpeed = sent.Length();
        if (MathF.Abs(now.Length() - sentSpeed) > SpeedTolerance * sentSpeed) {
            return true;
        }
        // Direction on the floor; the height part is left to the drift check, since floor points
        // tilt the velocity a little on every walk segment.
        var sentFlat = new Vector2(sent.X, sent.Y);
        var nowFlat = new Vector2(now.X, now.Y);
        float sentFlatLength = sentFlat.Length();
        float nowFlatLength = nowFlat.Length();
        if (sentFlatLength < 1f || nowFlatLength < 1f) {
            return sentFlatLength >= 1f || nowFlatLength >= 1f;
        }
        return Vector2.Dot(sentFlat, nowFlat) < TurnCosine * sentFlatLength * nowFlatLength;
    }
}
