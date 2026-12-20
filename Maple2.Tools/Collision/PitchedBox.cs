using System;
using System.Numerics;

namespace Maple2.Tools.Collision;

// A box standing on its base point, turned by a pitch about its width axis and then by a yaw about z
// (M = rotZ(yaw) * rotX(pitch), both in degrees): width along local x and depth along local y, both centred on the
// base, height up local z. Polygon and Height are the footprint and the z range of the whole box. A prism (a polygon
// raised between two heights) meets the box exactly when its polygon meets the footprint of the part of the box
// inside its heights: a rectangle with the whole width across, and along the facing the depth the turned side spans
// between those heights.
public sealed class PitchedBox : IPrism {
    private readonly Vector3 origin;
    private readonly float width;
    private readonly float halfDepth;
    private readonly float height;
    private readonly float yaw;
    private readonly float cos;
    private readonly float sin;

    public IPolygon Polygon { get; }
    public Range Height { get; }

    public PitchedBox(Vector3 origin, float width, float depth, float height, float yaw, float pitch) {
        this.origin = origin;
        this.width = width;
        halfDepth = depth / 2;
        this.height = height;
        this.yaw = yaw;
        float radians = pitch * MathF.PI / 180;
        cos = MathF.Cos(radians);
        sin = MathF.Sin(radians);

        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        float minZ = float.PositiveInfinity, maxZ = float.NegativeInfinity;
        for (int i = 0; i < 4; i++) {
            Vector2 corner = Corner(i);
            minY = MathF.Min(minY, corner.X);
            maxY = MathF.Max(maxY, corner.X);
            minZ = MathF.Min(minZ, corner.Y);
            maxZ = MathF.Max(maxZ, corner.Y);
        }
        Polygon = Footprint(minY, maxY);
        Height = new Range(minZ, maxZ);
    }

    // Corner i of the box's side (depth by height) after the pitch: x the depth along the facing, y the world height.
    // rotX turns (y, z) to (y cos - z sin, y sin + z cos).
    private Vector2 Corner(int i) {
        float y = i is 0 or 3 ? -halfDepth : halfDepth;
        float z = i < 2 ? 0 : height;
        return new Vector2(y * cos - z * sin, origin.Z + y * sin + z * cos);
    }

    // The width across the facing by the depth from minY to maxY along it, turned by the yaw about the base.
    private Rectangle Footprint(float minY, float maxY) {
        Vector2 middle = Vector2.Transform(new Vector2(0, (minY + maxY) / 2), Matrix3x2.CreateRotation(yaw * MathF.PI / 180));
        return new Rectangle(new Vector2(origin.X, origin.Y) + middle, width, maxY - minY, yaw);
    }

    public bool Contains(in Vector3 point, float epsilon = 1e-5f) {
        float radians = yaw * MathF.PI / 180;
        float yawCos = MathF.Cos(radians), yawSin = MathF.Sin(radians);
        float dx = point.X - origin.X, dy = point.Y - origin.Y, dz = point.Z - origin.Z;
        // Back through the yaw, then the pitch (the transposes of rotZ and rotX).
        float x = dx * yawCos + dy * yawSin;
        float turned = -dx * yawSin + dy * yawCos;
        float y = turned * cos + dz * sin;
        float z = -turned * sin + dz * cos;
        return MathF.Abs(x) <= width / 2 + epsilon && MathF.Abs(y) <= halfDepth + epsilon && z >= -epsilon && z <= height + epsilon;
    }

    public bool Intersects(IPrism prism) {
        if (!Height.Overlaps(prism.Height)) {
            return false;
        }

        // The depth the side spans between the prism's heights: its corners inside them and its edges' crossings.
        float min = prism.Height.Min, max = prism.Height.Max;
        float minY = float.PositiveInfinity, maxY = float.NegativeInfinity;
        for (int i = 0; i < 4; i++) {
            Vector2 from = Corner(i), to = Corner((i + 1) % 4);
            if (from.Y >= min && from.Y <= max) {
                minY = MathF.Min(minY, from.X);
                maxY = MathF.Max(maxY, from.X);
            }
            for (int side = 0; side < 2; side++) {
                float level = side == 0 ? min : max;
                if ((from.Y - level) * (to.Y - level) < 0) {
                    float across = from.X + (level - from.Y) / (to.Y - from.Y) * (to.X - from.X);
                    minY = MathF.Min(minY, across);
                    maxY = MathF.Max(maxY, across);
                }
            }
        }
        if (minY > maxY) {
            return false;
        }

        return prism.Polygon.Intersects(Footprint(minY, maxY));
    }

    public override string ToString() {
        return $"{Polygon}, [{Height.Min}, {Height.Max}], pitched";
    }
}
