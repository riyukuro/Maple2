using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;

namespace Maple2.Server.Game.Session;

// How the others see a player whose connection is lost while the session is held (extension SessionResume). Their
// clients go on with the last state they got, so one who was walking would walk on in place and one in a jump would
// hang in the air until the player is back.
public static class HeldPose {
    // A jump or a fall ends on the ground left last, when that is this near (three blocks).
    private const float MAX_DROP = 450;

    /// <summary>The state to show from now on, or null where the last one is no movement and can stay (a seat, an
    /// emotion, an instrument, a stun, a dead player).</summary>
    public static StateSync? Of(StateSync last, Vector3 ground) {
        switch (last.State) {
            case ActorState.Walk or ActorState.Crawl or ActorState.Dash or ActorState.Push or ActorState.Hit or ActorState.PcSkill
                or ActorState.Land or ActorState.SkillMagicControl or ActorState.FallDamage or ActorState.Ride:
                return Still(last, ActorState.Idle, ActorSubState.Idle_Idle, last.Position);
            case ActorState.Jump or ActorState.JumpTo or ActorState.Fall or ActorState.Glide:
                bool lands = ground != Vector3.Zero && Vector3.Distance(ground, last.Position) <= MAX_DROP;
                return Still(last, ActorState.Idle, ActorSubState.Idle_Idle, lands ? ground : last.Position);
            case ActorState.Ladder:
                return Still(last, ActorState.Ladder, ActorSubState.Ladder_Idle, last.Position);
            case ActorState.Rope:
                return Still(last, ActorState.Rope, ActorSubState.Rope_Idle, last.Position);
            case ActorState.Climb:
                return Still(last, ActorState.Climb, ActorSubState.Climb_Idle, last.Position);
            case ActorState.Swim or ActorState.SwimDash:
                return Still(last, ActorState.Swim, ActorSubState.Swim_Swim, last.Position);
            default:
                return null;
        }
    }

    private static StateSync Still(StateSync last, ActorState state, ActorSubState subState, Vector3 position) {
        return new StateSync {
            State = state,
            SubState = subState,
            Position = position,
            Rotation = last.Rotation,
            Unknown1 = last.Unknown1,
            Rotation2 = last.Rotation2,
            Unknown3 = last.Unknown3,
            SyncNumber = last.SyncNumber,
        };
    }
}
