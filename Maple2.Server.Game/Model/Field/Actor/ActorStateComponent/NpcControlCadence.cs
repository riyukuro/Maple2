using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Model.Enum;
using Maple2.Tools.Extensions;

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
/// </summary>
public sealed class NpcControlCadence {
    private float lastSpeed;
    private Vector3 lastVelocity;
    private ActorState lastState;
    private Vector3 lastPosition;
    private Vector3 lastFacing;
    private object? lastSkill;
    private long lastControlTick;

    /// <summary>
    /// The velocity the block reports: zero when the npc did not get anywhere this tick.
    /// </summary>
    public static Vector3 ReportedVelocity(Vector3 velocity, Vector3 position, Vector3 previousPosition, long tickDelta) {
        if (position.IsNearlyEqual(previousPosition, 1) && velocity != Vector3.Zero) {
            return Vector3.Zero;
        }
        return velocity;
    }

    /// <summary>
    /// True when a block is due on this tick.
    /// </summary>
    public bool Due(in NpcControlFrame frame) {
        bool due = false;
        if (lastControlTick < frame.Tick) {
            due = true;
            lastControlTick = frame.Tick + Constant.MaxNpcControlDelay;
        }

        due |= Math.Abs(frame.Speed - lastSpeed) > 0.01f;
        due |= frame.Velocity != lastVelocity;
        due |= frame.State != lastState;
        // The client does not place the npc from a sync packet while it flies the jump arc.
        due |= frame.Position != lastPosition && !frame.Jumping;
        due |= frame.Facing != lastFacing;
        due |= frame.Skill != lastSkill;

        lastSpeed = frame.Speed;
        lastVelocity = frame.Velocity;
        lastState = frame.State;
        lastPosition = frame.Position;
        lastFacing = frame.Facing;
        lastSkill = frame.Skill;
        return due;
    }

    /// <summary>
    /// A block went out on this tick with these values.
    /// </summary>
    public void Sent(long tick, Vector3 position, Vector3 velocity, object? skill) { }
}
