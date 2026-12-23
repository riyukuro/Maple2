using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Tools.VectorMath;

namespace Maple2.Model.Metadata.FieldEntity;

public enum FieldEntityType : byte {
    Unknown,
    Vibrate,
    SpawnTile, // for mob spawns
    BoxCollider, // for cube tiles (IsWhiteBox = false) & arbitrarily sized white boxes
    MeshCollider,
    Fluid,
    SellableTile,
    Cell, // for cells culled from the grid & demoted to AABB tree
}

public record FieldEntityId(
    ulong High,
    ulong Low,
    string Id) {
    public bool IsNull { get => High == 0 && Low == 0; }

    public static FieldEntityId FromString(string id) {
        ReadOnlySpan<char> idSpan = id.AsSpan();
        ulong high = ulong.Parse(idSpan.Slice(0, 16), System.Globalization.NumberStyles.HexNumber);
        ulong low = ulong.Parse(idSpan.Slice(16, 16), System.Globalization.NumberStyles.HexNumber);

        return new FieldEntityId(high, low, id);
    }
}

public record FieldEntity(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds);

public record FieldVibrateEntity(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds,
    int BreakDefense,
    int BreakTick,
    int VibrateIndex,
    // The map's hideGroupId: a vibrate object of a group starts hidden until an AI's showVibrate shows the group.
    int HideGroupId = 0,
    // The object's materialTag ("wood" for the trees, "stone" for the rocks): the code of the vibrate_object conditions.
    string MaterialTag = "",
    // The object's ShapeDimensions: the client's hit box for it (worldservice_1.cpp:6830-6864), x and z each way, y
    // ahead of its position; none (zero) and the client never hits it.
    Vector3 ShapeDimensions = default,
    // The map's resetTimer (ms): after its broken time a broken object stays down this long before it stands again
    // (CEntityVibrator::Update, entityvibrator.cpp:229-300); the server sends it nothing before brokenTick + resetTimer.
    int ResetTimer = 0) : FieldEntity(Id, Position, Rotation, Scale, Bounds);

public record FieldSpawnTile(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds) : FieldEntity(Id, Position, Rotation, Scale, Bounds);

public record FieldBoxColliderEntity(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds,
    Vector3 Size,
    bool IsWhiteBox,
    bool IsFluid,
    MapAttribute MapAttribute,
    // The client's PhysX shape group: a whitebox's PropCollisionGroup (worldservice_1.cpp:3748-3756), 9 for a
    // GeneratePhysX box (cubemapinformationservice_3.cpp:4342) but one whose own PropCollisionGroup is neither 0 nor 9.
    ushort CollisionGroup) : FieldEntity(Id, Position, Rotation, Scale, Bounds);

public record FieldMeshColliderEntity(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds,
    uint MeshLlid,
    MapAttribute MapAttribute) : FieldEntity(Id, Position, Rotation, Scale, Bounds);

public record FieldFluidEntity(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    LiquidType LiquidType,
    BoundingBox3 Bounds,
    uint MeshLlid,
    bool IsShallow,
    bool IsSurface,
    MapAttribute MapAttribute) : FieldMeshColliderEntity(Id, Position, Rotation, Scale, Bounds, MeshLlid, MapAttribute);

public record FieldCellEntities(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds,
    List<FieldEntity> Entities) : FieldEntity(Id, Position, Rotation, Scale, Bounds);

public record FieldSellableTile(
    FieldEntityId Id,
    Vector3 Position,
    Vector3 Rotation,
    float Scale,
    BoundingBox3 Bounds,
    int SellableGroup
) : FieldEntity(Id, Position, Rotation, Scale, Bounds);
