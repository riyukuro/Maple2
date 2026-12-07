using System.Numerics;
using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Util;

/// <summary>
/// How a summoned pet keeps up with its owner. The client sends no pet movement, so the server moves the pet.
/// The pet's petproperty row gives the distances: traceDistance (farther than this the pet follows) and
/// warpDistance (farther than this it is put next to the owner); 135 rows give 200 or 300 and 1200 or 3000.
/// The constants below are the fallback for a row that gives none; the stop distance and the warp height are
/// server choices (no table gives them). battleTraceDistance is not used: an owned pet does not fight here.
/// </summary>
public static class PetFollow {
    public enum Action { Stay, Walk, Warp }

    // Closer than this the pet stays where it is (a row's traceDistance, else this).
    public const float FollowDistance = 300f;
    // A walk ends this far from the owner, on the pet's side.
    public const float StopDistance = 150f;
    // Farther than this (a GM coordinate move, a fall, a lift) the pet is put next to the owner (a row's
    // warpDistance, else this).
    public const float WarpDistance = 1500f;
    public const float WarpHeight = 500f;
    // Player base run speed at MovementSpeed 100 (RideSpeed: 3.5 * 100). On the original server summoned pets
    // (MovementSpeed 150) run-follow at 350 * 1.5 = 525 u/s (KMS2 p50 523.8-524.0, GMS2 p50 524.1), scaling with owner
    // movement speed buffs and fast mounts. Loot pickup (state 0x32) runs at 525 * 1.5 = 787.5 u/s (KMS2/GMS2 p50 786.6-786.7).
    public const float PlayerBaseRunSpeed = 350f;
    public const float DefaultPetMoveRate = 1.5f;
    public const float PickSpeedMultiplier = 1.5f;
    // Strictly above one SmoothPath step (DotRecastHelper.STEP_SIZE * 100 = 50 u) so SmoothPath always emits >= 2 points.
    public const float MinStrollDistance = 60f;

    /// <summary>The follow and warp distances of a pet row; a missing or bad value takes the fallback.</summary>
    public static (float Follow, float Warp) Distances(PetMetadataDistance? distance) {
        float follow = distance != null && float.IsFinite(distance.Trace) && distance.Trace > 0 ? distance.Trace : FollowDistance;
        float warp = distance != null && float.IsFinite(distance.Warp) && distance.Warp > 0 ? distance.Warp : WarpDistance;
        // A warp closer than the follow distance would warp a pet that should walk.
        return (follow, MathF.Max(warp, follow));
    }

    /// <summary>How close to the owner a continuous run-follow stops: inside the trace distance and with margin for MoveTargetDistance.</summary>
    public static float StopDistanceFor(PetMetadataDistance? distance) {
        float follow = Distances(distance).Follow;
        return MathF.Max(0f, MathF.Min(StopDistance, MathF.Min(follow / 2f, follow - 20f)));
    }

    /// <summary>The owner's active mount speed in units/s (0 when unmounted or invalid), following RideSpeed.</summary>
    public static float OwnerRideSpeed(RideMetadataSpeed? speed, float ownerMoveSpeedStat, double ridingRate, double ridingRunRate) {
        if (speed == null) {
            return 0f;
        }
        float runRate = 1f + MathF.Max(0f, float.IsFinite((float) ridingRate) ? (float) ridingRate : 0f);
        float runXRate = speed.RunSpeed == speed.RunXSpeed ? runRate : 1f + MathF.Max(0f, float.IsFinite((float) ridingRunRate) ? (float) ridingRunRate : 0f);
        float rideBase = MathF.Max(
            float.IsFinite(speed.RunSpeed) ? speed.RunSpeed * runRate : 0f,
            float.IsFinite(speed.RunXSpeed) ? speed.RunXSpeed * runXRate : 0f);
        if (rideBase <= 0f) {
            return 0f;
        }
        float ownerRate = float.IsFinite(ownerMoveSpeedStat) && ownerMoveSpeedStat > 0
            ? Math.Clamp(ownerMoveSpeedStat / 100f, 1f, RideSpeed.MaxMoveRate)
            : 1f;
        return rideBase * RideSpeed.UnitsPerSpeed * ownerRate;
    }

    /// <summary>Run-follow catch-up speed in units/s: original server 525 u/s baseline, scaling with owner movement speed buffs and mounts.</summary>
    public static float CatchUpSpeed(float ownerMoveSpeedStat, float ownerRideSpeed, float petMoveSpeedStat) {
        float ownerRate = float.IsFinite(ownerMoveSpeedStat) && ownerMoveSpeedStat > 0
            ? Math.Clamp(ownerMoveSpeedStat / 100f, 1f, RideSpeed.MaxMoveRate)
            : 1f;
        float petRate = float.IsFinite(petMoveSpeedStat) && petMoveSpeedStat > 0
            ? MathF.Max(petMoveSpeedStat / 100f, DefaultPetMoveRate)
            : DefaultPetMoveRate;
        float baseFollow = PlayerBaseRunSpeed * ownerRate * petRate;
        float rideFollow = float.IsFinite(ownerRideSpeed) && ownerRideSpeed > 0 ? ownerRideSpeed : 0f;
        return MathF.Max(baseFollow, rideFollow);
    }

    /// <summary>Loot-pick run speed in units/s: original server 1.5x catch-up speed (787.5 u/s baseline).</summary>
    public static float PickSpeed(float ownerMoveSpeedStat, float ownerRideSpeed, float petMoveSpeedStat) =>
        CatchUpSpeed(ownerMoveSpeedStat, ownerRideSpeed, petMoveSpeedStat) * PickSpeedMultiplier;

    /// <summary>Maximum stroll radius around a still owner, capped inside the follow distance so strolling does not trigger run-follow.</summary>
    public static float StrollRadius(float moveArea, PetMetadataDistance? distance) {
        float follow = Distances(distance).Follow;
        float cap = MathF.Min(StopDistance, follow * 0.75f);
        float area = float.IsFinite(moveArea) && moveArea > 0 ? moveArea : StopDistance;
        return MathF.Max(0f, MathF.Min(area, cap));
    }

    /// <summary>Uniform random point inside a horizontal disk of <paramref name="radius"/> around <paramref name="owner"/>.</summary>
    public static Vector3 StrollPoint(Vector3 owner, float radius, Random random) {
        if (!IsFinite(owner) || !float.IsFinite(radius) || radius <= 0f) {
            return owner;
        }
        float r = radius * MathF.Sqrt(random.NextSingle());
        float angle = random.NextSingle() * MathF.Tau;
        return new Vector3(owner.X + MathF.Cos(angle) * r, owner.Y + MathF.Sin(angle) * r, owner.Z);
    }

    public static Action Decide(Vector3 pet, Vector3 owner, out Vector3 target) =>
        Decide(pet, owner, FollowDistance, WarpDistance, out target);

    public static Action Decide(Vector3 pet, Vector3 owner, PetMetadataDistance? distance, out Vector3 target) {
        (float follow, float warp) = Distances(distance);
        return Decide(pet, owner, follow, warp, out target);
    }

    private static Action Decide(Vector3 pet, Vector3 owner, float followDistance, float warpDistance, out Vector3 target) {
        target = pet;
        if (!IsFinite(pet) || !IsFinite(owner)) {
            target = owner;
            return IsFinite(owner) ? Action.Warp : Action.Stay;
        }

        Vector2 flat = new Vector2(pet.X - owner.X, pet.Y - owner.Y);
        float distance = flat.Length();
        if (distance > warpDistance || MathF.Abs(pet.Z - owner.Z) > WarpHeight) {
            target = owner;
            return Action.Warp;
        }

        if (distance <= followDistance) {
            return Action.Stay;
        }

        // The walk ends inside the follow distance, so it does not start again at once.
        Vector2 side = flat / distance * MathF.Min(StopDistance, followDistance / 2);
        target = new Vector3(owner.X + side.X, owner.Y + side.Y, owner.Z);
        return Action.Walk;
    }

    private static bool IsFinite(Vector3 v) => float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);
}
