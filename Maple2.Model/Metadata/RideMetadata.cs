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
    bool DisablePickUp = false);

public record RideMetadataSpeed(
    float WalkSpeed,
    float RunSpeed,
    float RunXSpeed,
    float SwimSpeed);

// The ride's box, riding/<id>.xml <collision> (RideeData::Collision, ridingtable.cpp:396-434; 100 by 100 by 100 and no
// physic where the row leaves an attribute or the element out). While a player rides, its hit box is the ride's
// (PCBase::vfunc_26, pcbase.cpp:969-974), set from this box (Ridee::vfunc_10, ridee.cpp:454-458). A ride without
// one (built by hand) leaves the rider the PC box.
public record RideMetadataCollision(float Width, float Height, float Depth, bool Physic) {
    public static readonly RideMetadataCollision Default = new(100f, 100f, 100f, false);
}
