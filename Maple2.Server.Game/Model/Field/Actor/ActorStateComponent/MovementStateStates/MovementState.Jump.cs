using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Game.Model.ActorStateComponent;

public partial class MovementState {
    // Duration of a 1-block step jump on the server: 100 ms past the client's 0.45 s relative jump arc
    // (AiJump.DefaultDuration) so the client finishes the arc before the next walk/run control block lands
    // even under 30 fps frame cadence or network jitter.
    public const float StepJumpDuration = 0.55f;

    // The AI jump or 1-block step jump in flight: the client flies the npc from the one jump packet over its duration
    // and does not place it from the sync packets until it lands, so the server moves its own position along the same
    // arc meanwhile (the in-air skill's attacks and the players' hits then meet the npc where the client shows it).
    private (Vector3 From, Vector3 To, float Scale, long StartTick, long ArcDuration, long HoldDuration, bool IsStep)? jump;

    public bool IsJumping => jump != null;
    public bool IsStepJumping => jump is { IsStep: true };
    // An AI jump the AI still waits for: its next node runs at the landing (AiJump.LandingLead before the arc ends),
    // never in the update that sent the jump.
    public bool HoldsJump => jump is { IsStep: false } arc
        && actor.Field.FieldTick - arc.StartTick < Math.Max(1, arc.ArcDuration - (long) (AiJump.LandingLead * 1000));
    // The flying npc has nothing else to show: its control blocks keep the jump state and sequence, as the recorded ones
    // do (state 6, sequence -1, the jump block's own serial).
    public bool ShowsJump => HoldsJump && State is (ActorState.Idle or ActorState.Walk);

    public void StartJump(Vector3 from, Vector3 to, float durationSeconds, float scale) {
        long duration = (long) Math.Max(1, MathF.Round(durationSeconds * 1000));
        jump = (from, to, scale, actor.Field.FieldTick, duration, duration, false);
        actor.Position = from;
    }

    // Starts a 1-block step jump along a navmesh off-mesh link: faces the landing block, sends one relative Jump_A
    // control packet, and flies the server position along the same 0.45 s arc while pausing the walk.
    public void StartStepJump(Vector3 from, Vector3 to) {
        long tick = actor.Field.FieldTick;
        long arcMs = (long) MathF.Round(AiJump.DefaultDuration * 1000);
        long holdMs = (long) MathF.Round(StepJumpDuration * 1000);
        jump = (from, to, 1f, tick, arcMs, holdMs, true);
        actor.Position = from;
        Velocity = Vector3.Zero;
        cadenceVelocity = Vector3.Zero;
        stuckTicks = 0;
        walkSegmentSet = false;

        var horizontal = new Vector3(to.X - from.X, to.Y - from.Y, 0);
        if (horizontal.LengthSquared() > 1e-4f) {
            actor.Transform.LookTo(Vector3.Normalize(horizontal));
        }

        actor.SequenceCounter++;
        actor.Field.Broadcast(NpcControlPacket.StepJump(actor, from, to));
        ControlSent();
        actor.SendControl = false;
    }

    private void JumpUpdate(long tickCount) {
        if (jump is not { } arc) {
            return;
        }

        long elapsed = tickCount - arc.StartTick;
        if (elapsed >= arc.HoldDuration) {
            actor.Position = arc.To;
            jump = null;
            if (arc.IsStep) {
                actor.Navigation?.UpdatePosition(arc.To);
            }
            return;
        }
        float t = Math.Min(1f, (float) elapsed / arc.ArcDuration);
        actor.Position = AiJump.Point(arc.From, arc.To, arc.Scale, t);
    }
}
