using System.Numerics;

namespace Maple2.Model.Validators;

/// <summary>
/// The values of a home ball (HomeAction 7) the client can send. The ball's owner sends its place and speeds, any player
/// who kicks it a force and the direction from the ball to that player (CUGCBallObject, ugcballobject.cpp:107-268).
/// </summary>
public static class HomeBallRules {
    // A cube's coordinate is a signed byte of 150 units: no home reaches further, so no ball that is still in it does.
    public const float Reach = 128 * 150f;
    // Chosen here, in m/s and rad/s: a kick of the largest force gives a ball of mass 1 about 50 m/s in one physics step
    // of 1/60 s, so this leaves room for several players' kicks at once. PhysX itself turns no body faster than 7 rad/s by default.
    public const float MaxSpeed = 500f;
    public const float MaxTurn = 100f;
    // The force is (d + (0, 0, 0.75)) * 1500 with d the kick's direction, a unit vector (ugcballobject.cpp:120-122).
    public const float KickForce = 1500f;
    public const float KickLift = 0.75f;
    private const float Tolerance = 0.01f;

    public static bool IsMove(Vector3 position, Vector3 velocity, Vector3 turn) =>
        Within(position, Reach) && velocity.Length() <= MaxSpeed && turn.Length() <= MaxTurn;

    public static bool IsHit(Vector3 force, Vector3 direction) =>
        (force / KickForce - new Vector3(0, 0, KickLift)).Length() <= 1f + Tolerance && direction.Length() <= 1f + Tolerance;

    private static bool Within(Vector3 value, float reach) =>
        MathF.Abs(value.X) <= reach && MathF.Abs(value.Y) <= reach && MathF.Abs(value.Z) <= reach;
}
