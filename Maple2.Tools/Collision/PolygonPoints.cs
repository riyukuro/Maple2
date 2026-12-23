using System.Numerics;

namespace Maple2.Tools.Collision;

public static class PolygonPoints {
    // The middle of a shape: a circle's origin, the mean of a polygon's corners.
    public static Vector2 Center(this IPolygon shape) {
        if (shape is Circle circle) {
            return circle.Origin;
        }
        if (shape is not Polygon { Points: var points }) { // a point
            return new Vector2(shape.AxisProjection(Vector2.UnitX).Min, shape.AxisProjection(Vector2.UnitY).Min);
        }
        if (points.Length == 0) {
            return default;
        }
        Vector2 sum = Vector2.Zero;
        foreach (Vector2 corner in points) {
            sum += corner;
        }
        return sum / points.Length;
    }

    // The shape's point nearest to a point: the point itself when it is inside.
    public static Vector2 Nearest(this IPolygon shape, in Vector2 point) {
        if (shape.Contains(point)) {
            return point;
        }
        if (shape is Circle circle) {
            Vector2 way = point - circle.Origin;
            return circle.Origin + way * (circle.Radius / way.Length());
        }
        if (shape is not Polygon { Points: { Length: > 0 } points }) {
            return shape.Center();
        }
        Vector2 nearest = points[0];
        float least = float.MaxValue;
        for (int i = 0; i < points.Length; i++) {
            Vector2 start = points[i], edge = points[(i + 1) % points.Length] - start;
            float length = edge.LengthSquared();
            Vector2 at = length > 0 ? start + edge * float.Clamp(Vector2.Dot(point - start, edge) / length, 0, 1) : start;
            float distance = Vector2.DistanceSquared(at, point);
            if (distance < least) {
                least = distance;
                nearest = at;
            }
        }
        return nearest;
    }
}
