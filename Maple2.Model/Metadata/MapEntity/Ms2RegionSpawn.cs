using System.Numerics;

namespace Maple2.Model.Metadata;

public record Ms2RegionSpawn(
    int Id,
    bool UseRotAsSpawnDir,
    Vector3 Position,
    Vector3 Rotation,
    Vector3 RegionDimension = default,
    float SpawnRadius = 0
) : MapBlock {
    // The reach of a region point without a dimension (and the one every point had before the dimension was read).
    public const int DefaultSpawnDistance = 250;

    // How far from the point its mobs stand: the marker's own SpawnRadius when it has one (9 KR markers, all 450), else
    // the half of the shorter side of the box the map data gives the marker
    // (450 on 9,808 of the 10,153 mob markers: 225; the 150-cubes 75; the 750x750 ones 375), so a mob stays inside
    // its box. A marker without a dimension keeps the 250 of before.
    public int SpawnDistance {
        get {
            if (SpawnRadius >= 1) {
                return (int) SpawnRadius;
            }
            float side = MathF.Min(MathF.Abs(RegionDimension.X), MathF.Abs(RegionDimension.Y));
            return side >= 2 ? (int) (side / 2) : DefaultSpawnDistance;
        }
    }
}
