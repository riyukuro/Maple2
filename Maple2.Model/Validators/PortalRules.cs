using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Tools.Extensions;

namespace Maple2.Model.Validators;

// RequestMoveField 0 (portal use): the client uses only a portal whose box holds the character (PortalAction::vfunc_1,
// actionkeyobject.cpp:860; WorldService::FUN_141bc2c90, worldservice_1.cpp:4231). The box (Unk_PortalBox, portal.cpp:112)
// is half the portal's size each way, turned by its Z rotation about its position, and its centre moved by the
// xblock's offset in world space; X and Y rotation are not read.
public static class PortalRules {
    // A TargetFieldSN of -1 names the portal's own field: the client's table exporter writes the field the portal is in
    // for it (TableExporter, tableexporter.cpp:763). 02020112 (27001001) leads between its rooms by such portals, which
    // were taken as a move to map -1 and refused.
    public const int OwnFieldTarget = -1;

    public static Portal InField(Portal portal, int mapId) =>
        portal.TargetMapId == OwnFieldTarget ? portal with { TargetMapId = mapId } : portal;

    // The PortalOffset of the client's templates for a portal the server spawns (WorldService::RegisterPortal,
    // worldservice_1.cpp:9035-9046): the packet does not carry it, and the client adds it to the packet's position for the
    // box (Unk_PortalBox::FUN_14169b080, portal.cpp:117).
    public static readonly Vector3 SpawnedOffset = new(0, 0, 100);

    // Whether the point is in the box grown by slack each way. A portal the server spawned has no offset; the client
    // takes its box from the packet, so a box centred on the position alone is tested too.
    public static bool InBox(Vector3 point, Vector3 position, Vector3 rotation, Vector3 dimension, Vector3 offset, float slack) {
        return InBox(point, position + offset, rotation.Z, dimension, slack)
            || (offset != Vector3.Zero && InBox(point, position, rotation.Z, dimension, slack));
    }

    // A character makes a sync record when its state, move input or facing changes, or once a second (MyPC's new-record
    // test, mypc.cpp:2308), so while it drops with no input the server keeps the spot where the fall began. The client
    // uses a touch portal as soon as its character drops into the box (PortalAction::vfunc_1, actionkeyobject.cpp:860),
    // and the request carries no position (MyPC::SendRequestMoveFieldMode0, mypc.cpp:3143): a pit's catch box far under
    // the floor is used while the server still has the character on the floor. A falling or jumping character therefore
    // counts for a box right under it: in the box's footprint (turned by Z, grown by slack) and not below its bottom.
    public static bool Airborne(ActorState state) => state is ActorState.Fall or ActorState.Jump or ActorState.JumpTo;

    public static bool FallsInto(Vector3 point, Vector3 position, Vector3 rotation, Vector3 dimension, Vector3 offset, float slack) {
        return FallsInto(point, position + offset, rotation.Z, dimension, slack)
            || (offset != Vector3.Zero && FallsInto(point, position, rotation.Z, dimension, slack));
    }

    // How far past the box edge a moved arrival stands: the client's box test includes the edge.
    public const float ArrivalClearance = 15f;

    // Where a player placed at a touch portal stands. The client enters a touch portal on contact and skips only the
    // portal it used last (PortalAction::vfunc_1, actionkeyobject.cpp:860), so an arrival placed in the box of a
    // destination that is (or is later turned) on enters it again at once and goes back. A spot in the client's box (the
    // one moved by the offset) moves on along the portal's front axis, the axis arrivals are placed along, to just past
    // the box; a spot outside it stays. The box at the position alone is only the server's allowance for a spawned
    // portal: a portal whose box is far from its position (a pit's catch zone sending back up) keeps its spot.
    public static Vector3 OutOfBox(Vector3 spot, Vector3 position, Vector3 rotation, Vector3 dimension, Vector3 offset) {
        Vector3 center = position + offset;
        if (!InBox(spot, center, rotation.Z, dimension, 0)) {
            return spot;
        }
        // The front axis is the box's Y axis: the spot's distance along it from the centre, then on to the edge.
        Vector3 front = Vector3.Zero.Offset(1f, rotation.Z);
        float along = Vector3.Dot(spot - center, front);
        return spot + front * (MathF.Abs(dimension.Y) / 2 + ArrivalClearance - along);
    }

    private static bool InBox(Vector3 point, Vector3 center, float degrees, Vector3 dimension, float slack) {
        return InFootprint(point, center, degrees, dimension, slack)
            && MathF.Abs(point.Z - center.Z) <= MathF.Abs(dimension.Z) / 2 + slack;
    }

    private static bool FallsInto(Vector3 point, Vector3 center, float degrees, Vector3 dimension, float slack) {
        return InFootprint(point, center, degrees, dimension, slack)
            && point.Z - center.Z >= -(MathF.Abs(dimension.Z) / 2 + slack);
    }

    private static bool InFootprint(Vector3 point, Vector3 center, float degrees, Vector3 dimension, float slack) {
        Vector3 local = point - center;
        float radians = -degrees * MathF.PI / 180f;
        float cos = MathF.Cos(radians), sin = MathF.Sin(radians);
        float x = local.X * cos - local.Y * sin;
        float y = local.X * sin + local.Y * cos;
        return MathF.Abs(x) <= MathF.Abs(dimension.X) / 2 + slack
            && MathF.Abs(y) <= MathF.Abs(dimension.Y) / 2 + slack;
    }
}
