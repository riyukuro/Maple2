using System.Numerics;

namespace Maple2.Model.Metadata;

public record Breakable(
    bool Visible,
    int Id,
    int HideTime,
    int ResetTime,
    int GlobalDropBoxId,
    float MoveTimeOffset,
    Vector3 Position,
    Vector3 Rotation,
    // moveDistance: how far the client moves the object from its position along its move direction
    // (CBreakableObject, breakableobject.cpp:424, :596-605); ShapeDimensions: the box its hits meet (m_ptSize).
    float MoveDistance = 0,
    Vector3 ShapeDimensions = default,
    // The move cycle (CBreakableObject, breakableobject.cpp:383-389, :600-621): moveDuration (seconds one way),
    // moveStopDurationS / moveStopDurationE (the waits at the start and the end) and moveRoundType (1: the cycle ends
    // at the end wait).
    float MoveDuration = 0,
    float MoveStopStart = 0,
    float MoveStopEnd = 0,
    int MoveRoundType = 0,
    // individualDropBoxId: the box rolled for the player who breaks it, besides the global one.
    int IndividualDropBoxId = 0)
: MapBlock;

public record BreakableActor(
    bool Visible,
    int Id,
    int HideTime,
    int ResetTime,
    int GlobalDropBoxId,
    Vector3 Position,
    Vector3 Rotation,
    float MoveTimeOffset = 0,
    float MoveDistance = 0,
    Vector3 ShapeDimensions = default,
    float MoveDuration = 0,
    float MoveStopStart = 0,
    float MoveStopEnd = 0,
    int MoveRoundType = 0,
    int IndividualDropBoxId = 0)
: MapBlock;
