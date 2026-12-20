using System.Numerics;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.Collision;
using Maple2.Tools.Extensions;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Game.Util;

/// <summary>
/// Vibrate 0x26, the client's tag packet (WorldService::FUN_141bc3560, worldservice_1.cpp:9220): a skill's attack
/// area (a tag of its attack point) that meets a vibrate object's range sends one packet for it, then puts the
/// object in the tag's entered set, so a tag sends once per object. An object hidden by its group (AiVibrate) has no
/// collision on the client and meets no tag. The packet names the cast's skill uid, the tag's skill id and level and
/// its attack point.
/// </summary>
public static class VibrateRules {
    public enum Refusal {
        None,
        NoObject, // no vibrate object of the field has the id
        Hidden, // the object's group is hidden
        Broken, // the object is broken: the client skips a busy vibrator's tags (FUN_1411cd550, worldservice_1.cpp:9172)
        OtherSkill, // the skill id or level is not the cast's
        Spent, // the object already had one packet for each tag the attack point declared
    }

    // take: counts the packet against the cast's budget; called only when nothing else refuses it.
    public static Refusal Check(bool known, bool hidden, bool broken, bool sameSkill, Func<bool> take) {
        if (!known) {
            return Refusal.NoObject;
        }
        if (hidden) {
            return Refusal.Hidden;
        }
        if (broken) {
            return Refusal.Broken;
        }
        if (!sameSkill) {
            return Refusal.OtherSkill;
        }
        return take() ? Refusal.None : Refusal.Spent;
    }

    /// <summary>
    /// The Vibrate packets one cast has taken. Each firing of an attack point makes its tags and sends the attack
    /// point packet that declares them, before any of the tags is placed (StateSkill, stateskill.cpp:1348-1370; a tag
    /// joins the tag ranges only when its magic spawns, CMagic::FUN_141462490). A tag sends once per object: so an
    /// object takes at most as many packets as the attack point's taken packets declared attacks (SkillHitBudget),
    /// and none when they declared none.
    /// </summary>
    public sealed class Budget {
        private readonly Dictionary<(byte, string), int> taken = new();

        public bool Take(byte attackPoint, string entityId, int attacks) {
            int used = taken.GetValueOrDefault((attackPoint, entityId));
            if (used >= attacks) {
                return false;
            }
            taken[(attackPoint, entityId)] = used + 1;
            return true;
        }
    }

    // The box an npc attack's area meets a vibrate object with: a cube of the object's size standing on its position
    // (half its size each way along x and y, its size up along z), turned by its rotation. The objects the official
    // server sent for Pamokan's wall-breaking attack in Ignicore (skill 50100869) are exactly those this box meets
    // (NpcVibrateDataTests); the client's own tag box (worldservice_1.cpp:6819-6866, its size each way along x and
    // z) reaches objects the server did not send. As a shape: the footprint of its eight corners (their convex hull,
    // counter-clockwise; one or two points for an object flat along a side, met as a point or a segment), from the
    // lowest corner to the highest, and a circle that holds the footprint. An object of no size has no footprint: an
    // area meets it when it holds the object's position. Objects never move, so a map's shapes are made once
    // (Shapes) and every attack only reads them.
    public readonly struct ObjectShape {
        public readonly Vector3 Position;
        public readonly Vector2[]? Footprint;
        public readonly float Low;
        public readonly float High;
        public readonly Vector2 Center;
        public readonly float Radius;

        public ObjectShape(FieldVibrateEntity vibrate) {
            Position = vibrate.Position;
            Vector3 size = vibrate.ShapeDimensions;
            if (size == Vector3.Zero) {
                Low = High = Position.Z;
                Center = new Vector2(Position.X, Position.Y);
                return;
            }
            // The official server turns the box about x, then about y the other way round, then about z: an object
            // tilted about x or y lies where its sends put it. Scored against every object the official server sent
            // or skipped on KR (516) and NA (3211): 175 + 302 mismatches with this turn, 368 + 473 turning about z only
            // (KR 50100749 on 02000332: 38 sent objects missed turning about z only, 1 with this turn).
            Vector3 angle = vibrate.Rotation.AnglesToRadians();
            Matrix4x4 turn = Matrix4x4.CreateRotationX(angle.X) * Matrix4x4.CreateRotationY(-angle.Y) * Matrix4x4.CreateRotationZ(angle.Z);
            var corners = new Vector2[8];
            float low = float.MaxValue, high = float.MinValue;
            for (int i = 0; i < 8; i++) {
                var local = new Vector3(((i & 1) == 0 ? -0.5f : 0.5f) * size.X, ((i & 2) == 0 ? -0.5f : 0.5f) * size.Y, (i & 4) == 0 ? 0 : size.Z);
                Vector3 corner = Vector3.Transform(local, turn) + Position;
                corners[i] = new Vector2(corner.X, corner.Y);
                low = MathF.Min(low, corner.Z);
                high = MathF.Max(high, corner.Z);
            }
            Footprint = Hull(corners);
            Low = low;
            High = high;
            (Center, Radius) = Bound(Footprint);
        }
    }

    private static readonly ConditionalWeakTable<FieldAccelerationStructure, ObjectShape[]> MapShapes = new();

    // The shapes of a map's vibrate objects, in the order of its VibrateEntities, made on the first attack that needs
    // them and shared by every field of the map.
    public static ObjectShape[] Shapes(FieldAccelerationStructure structure) {
        ObjectShape[] shapes = MapShapes.GetValue(structure, static built => Shapes(built.VibrateEntities));
        if (shapes.Length != structure.VibrateEntities.Length) {
            shapes = Shapes(structure.VibrateEntities);
            MapShapes.AddOrUpdate(structure, shapes);
        }
        return shapes;
    }

    public static ObjectShape[] Shapes(ReadOnlySpan<FieldVibrateEntity> vibrates) {
        var shapes = new ObjectShape[vibrates.Length];
        for (int i = 0; i < vibrates.Length; i++) {
            shapes[i] = new ObjectShape(vibrates[i]);
        }
        return shapes;
    }

    // An attack's area with a circle that holds it, so an object far from it is passed over without the full test.
    // An area of a shape not known here has no bound.
    public readonly struct Area {
        public readonly Prism Prism;
        public readonly Vector2 Center;
        public readonly float Radius;

        public Area(in Prism prism) {
            Prism = prism;
            (Center, Radius) = prism.Polygon switch {
                Circle circle => (circle.Origin, circle.Radius),
                Polygon { Points.Length: > 0 } polygon => Bound(polygon.Points),
                _ => (Vector2.Zero, float.PositiveInfinity),
            };
        }
    }

    // Whether an attack's area meets the object. Allocates nothing.
    public static bool Meets(in ObjectShape shape, in Area area) {
        Prism prism = area.Prism;
        if (shape.Footprint is not { } footprint) {
            return prism.Contains(shape.Position);
        }
        if (prism.Height.Max < shape.Low || prism.Height.Min > shape.High) {
            return false;
        }
        float reach = area.Radius + shape.Radius;
        if (Vector2.DistanceSquared(area.Center, shape.Center) > reach * reach) {
            return false;
        }
        return prism.Polygon switch {
            HoleCircle hole => !Within(footprint, hole.Origin, hole.InnerRadius) && CircleMeets(hole.Origin, hole.Radius, footprint),
            Circle circle => CircleMeets(circle.Origin, circle.Radius, footprint),
            Polygon polygon => PolygonsMeet(polygon.Points, footprint),
            _ => false,
        };
    }

    // Whether an attack's area meets the object. A range of no shape meets nothing.
    public static bool Meets(FieldVibrateEntity vibrate, in Prism area, SkillMetadataRange range) =>
        range.Type != SkillRegion.None && Meets(new ObjectShape(vibrate), new Area(area));

    // The objects an npc's attack is sent for: those not hidden by their group whose shape the attack's area meets.
    public static List<FieldVibrateEntity> Met(ReadOnlySpan<FieldVibrateEntity> vibrates, in Prism area, SkillMetadataRange range,
                                               Func<string, bool> hidden) {
        var met = new List<FieldVibrateEntity>();
        if (range.Type == SkillRegion.None) {
            return met;
        }
        var bounded = new Area(area);
        foreach (FieldVibrateEntity vibrate in vibrates) {
            if (!hidden(vibrate.Id.Id) && Meets(new ObjectShape(vibrate), bounded)) {
                met.Add(vibrate);
            }
        }
        return met;
    }

    // Separating axes, as Polygon.Intersects tests them (the edge normals of both, ranges touching meet).
    private static bool PolygonsMeet(Vector2[] area, Vector2[] footprint) {
        return !Separates(footprint, footprint, area) && !Separates(area, footprint, area);
    }

    // Whether an edge normal of the edges' polygon parts a from b.
    private static bool Separates(Vector2[] edges, Vector2[] a, Vector2[] b) {
        for (int i = 0; i < edges.Length; i++) {
            Vector2 edge = edges[i] - edges[(i + 1) % edges.Length];
            var axis = new Vector2(edge.Y, -edge.X);
            (float aMin, float aMax) = Project(a, axis);
            (float bMin, float bMax) = Project(b, axis);
            if (aMax < bMin || aMin > bMax) {
                return true;
            }
        }
        return false;
    }

    // A circle against a convex footprint, as Polygon.Intersects tests a Circle: the axis from the circle's origin to
    // the footprint's nearest corner, then the footprint's edge normals.
    private static bool CircleMeets(Vector2 origin, float radius, Vector2[] footprint) {
        Vector2 nearest = footprint[0];
        float least = float.MaxValue;
        foreach (Vector2 point in footprint) {
            float distance = Vector2.DistanceSquared(origin, point);
            if (distance < least) {
                least = distance;
                nearest = point;
            }
        }
        if (CircleSeparated(nearest - origin, origin, radius, footprint)) {
            return false;
        }
        for (int i = 0; i < footprint.Length; i++) {
            Vector2 edge = footprint[i] - footprint[(i + 1) % footprint.Length];
            if (CircleSeparated(new Vector2(edge.Y, -edge.X), origin, radius, footprint)) {
                return false;
            }
        }
        return true;
    }

    private static bool CircleSeparated(Vector2 axis, Vector2 origin, float radius, Vector2[] footprint) {
        float center = Vector2.Dot(axis, origin);
        float reach = radius * axis.Length();
        (float min, float max) = Project(footprint, axis);
        return max < center - reach || min > center + reach;
    }

    // Whether every point lies in the circle (a hole circle's hole holds the whole footprint: HoleCircle.Intersects).
    private static bool Within(Vector2[] points, Vector2 origin, float radius) {
        float reach = radius + 1e-5f;
        foreach (Vector2 point in points) {
            if (Vector2.DistanceSquared(origin, point) > reach * reach) {
                return false;
            }
        }
        return true;
    }

    private static (float Min, float Max) Project(Vector2[] points, Vector2 axis) {
        float min = Vector2.Dot(axis, points[0]);
        float max = min;
        for (int i = 1; i < points.Length; i++) {
            float projection = Vector2.Dot(axis, points[i]);
            min = MathF.Min(min, projection);
            max = MathF.Max(max, projection);
        }
        return (min, max);
    }

    // A circle that holds the points: around their mean, out to the farthest.
    private static (Vector2 Center, float Radius) Bound(Vector2[] points) {
        Vector2 center = Vector2.Zero;
        foreach (Vector2 point in points) {
            center += point;
        }
        center /= points.Length;
        float radius = 0;
        foreach (Vector2 point in points) {
            radius = MathF.Max(radius, Vector2.Distance(center, point));
        }
        return (center, radius + 1e-3f);
    }

    // The convex hull of the points, counter-clockwise (monotone chain); a single point or a segment when they lie on
    // one.
    private static Vector2[] Hull(Vector2[] points) {
        Vector2[] sorted = points.OrderBy(point => point.X).ThenBy(point => point.Y).ToArray();
        var hull = new Vector2[2 * sorted.Length];
        int count = 0;
        for (int i = 0; i < sorted.Length; i++) {
            while (count >= 2 && Cross(hull[count - 2], hull[count - 1], sorted[i]) <= 0) {
                count--;
            }
            hull[count++] = sorted[i];
        }
        for (int i = sorted.Length - 2, lower = count + 1; i >= 0; i--) {
            while (count >= lower && Cross(hull[count - 2], hull[count - 1], sorted[i]) <= 0) {
                count--;
            }
            hull[count++] = sorted[i];
        }
        return hull[..Math.Max(1, count - 1)];
    }

    private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
}
