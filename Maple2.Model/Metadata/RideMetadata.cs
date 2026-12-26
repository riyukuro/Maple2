using Maple2.Model.Enum;

namespace Maple2.Model.Metadata;

public record RideMetadata(
    int Id,
    string Model,
    RideMetadataBasic Basic,
    RideMetadataSpeed Speed,
    IReadOnlyDictionary<BasicAttribute, long> Stats,
    RideMetadataCollision? Collision = null);

public record RideMetadataBasic(
    RideOnType Type,
    int SkillSetId,
    float SummonTime,
    long RunXStamina,
    bool EnableSwim,
    int FallDamageDown,
    int Passengers,
    bool DisablePickUp = false,
    // Whether the ride has the get-off button (riding/<id>.xml <basic enableRideOffUI>); null in data ingested before it was read.
    bool? EnableRideOffUi = null);

public record RideMetadataSpeed(
    float WalkSpeed,
    float RunSpeed,
    float RunXSpeed,
    float SwimSpeed);

// The ride's box, riding/<id>.xml <collision> (RideeData::Collision, ridingtable.cpp:396-434; 100 by 100 by 100 and no
// physic where the row leaves an attribute or the element out). While a player rides, its hit box is the ride's
// (PCBase::vfunc_26, pcbase.cpp:969-974), set from this box (Ridee::vfunc_10, ridee.cpp:454-458). A ride without
// one (built by hand) leaves the rider the PC box.
// Scale is the ride's <basic scale> (1 where the row leaves it out, ridingtable.cpp:248, :351). The ride takes it as
// its scale (Ridee init SetScaleAC, ridee.cpp:434; GameObject::vfunc_9 SetScale, gameobject.cpp:240), and the box is
// posed at it (GameObject::vfunc_50 passes GetScale(), gameobject.cpp:1031-1039, and CBoxCollision::vfunc_3 scales the
// bounds and the centre), so the box the client tests is the size here times Scale.
public record RideMetadataCollision(float Width, float Height, float Depth, bool Physic, float Scale = 1f) {
    public static readonly RideMetadataCollision Default = new(100f, 100f, 100f, false);
}
