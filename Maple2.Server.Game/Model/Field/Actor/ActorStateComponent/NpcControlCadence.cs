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
    bool Jumping = false);

/// <summary>
/// Decides on which ticks an npc's control block (NpcControl) goes out.
/// The client draws an npc on a straight line from its last block (position + velocity * time, CNpc::ApplySyncBlock),
/// so a block is needed when that line goes wrong, and otherwise only now and then:
/// <list type="bullet">
/// <item>at once when the npc starts or stops moving, turns or changes speed while moving, is moved off the drawn
/// line (knockback, warp, a stuck walk), changes state (stun, hit end, spawn end), or starts a skill or skill motion;</item>
/// <item>else every <see cref="TalkIntervalMs"/> while a player talks to it, every <see cref="BattleIntervalMs"/>
/// in battle, while spawning and while casting, and every <see cref="IdleIntervalMs"/> otherwise.</item>
/// </list>
/// A change of facing or animation while standing waits for the next periodic block. While the npc flies an AI
/// jump the client does not place it from these blocks, so only the period applies until it lands.
/// </summary>
public sealed class NpcControlCadence {
    public const long IdleIntervalMs = 400;
    public const long BattleIntervalMs = 200;
    public const long TalkIntervalMs = 100;
    // Off the drawn line by more than this many units along the floor, or this many in height: send.
    public const float DriftTolerance = 12f;
    public const float HeightTolerance = 5f;
    // Turn of more than 3 degrees, or speed change of more than 3%, while moving: send.
    private const float TurnCosine = 0.99863f;
    private const float SpeedTolerance = 0.03f;

    private bool hasSent;
    private long sentTick;
    private Vector3 sentPosition;
    private Vector3 sentVelocity;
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

    public static long IntervalMs(in NpcControlFrame frame) {
        if (frame.Talking) {
            return TalkIntervalMs;
        }
        if (frame.InBattle || frame.State is ActorState.Spawn or ActorState.Regen or ActorState.PcSkill) {
            return BattleIntervalMs;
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
    public void Sent(long tick, Vector3 position, Vector3 velocity, object? skill, ActorState state) {
        hasSent = true;
        sentTick = tick;
        sentPosition = position;
        sentVelocity = velocity;
        sentSkill = skill;
        sentState = state;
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
