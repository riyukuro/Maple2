using System.Numerics;

namespace Maple2.Model.Metadata;

public record Ms2RegionSkill(
    int SkillId,
    short Level,
    int Interval,
    Vector3 Position,
    Vector3 Rotation
) : MapBlock;

// An MS2SafeZone marker: a standing point on the permanent floor of the map's play area. The client never reads it
// (server-side data), Visible is the marker's IsVisible flag.
public record Ms2SafeZone(
    Vector3 Position,
    Vector3 Rotation,
    bool Visible
) : MapBlock;

public record Ms2CubeSkill(
    int SkillId,
    short Level,
    Vector3 Position,
    Vector3 Rotation
) : Ms2RegionSkill(SkillId, Level, 0, Position, Rotation);
