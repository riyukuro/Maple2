using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.Collision;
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
        OtherSkill, // the skill id or level is not the cast's
        Spent, // the object already had one packet for each tag the attack point declared
    }

    // take: counts the packet against the cast's budget; called only when nothing else refuses it.
    public static Refusal Check(bool known, bool hidden, bool sameSkill, Func<bool> take) {
        if (!known) {
            return Refusal.NoObject;
        }
        if (hidden) {
            return Refusal.Hidden;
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
    // z) reaches objects the server did not send. An object of no size has no box (see Meets). As a prism: the
    // footprint of its eight corners, from the lowest corner to the highest.
    public static Prism? ObjectBox(FieldVibrateEntity vibrate) {
        Vector3 size = vibrate.ShapeDimensions;
        if (size == Vector3.Zero) {
            return null;
        }
        var transform = new Transform {
            Position = vibrate.Position,
            RotationAnglesDegrees = vibrate.Rotation,
        };
        Matrix4x4 frame = transform.Transformation;
        var corners = new Vector2[8];
        float low = float.MaxValue, high = float.MinValue;
        for (int i = 0; i < 8; i++) {
            var local = new Vector3(((i & 1) == 0 ? -0.5f : 0.5f) * size.X, ((i & 2) == 0 ? -0.5f : 0.5f) * size.Y, (i & 4) == 0 ? 0 : size.Z);
            Vector3 corner = Vector3.Transform(local, frame);
            corners[i] = new Vector2(corner.X, corner.Y);
            low = MathF.Min(low, corner.Z);
            high = MathF.Max(high, corner.Z);
        }
        return new Prism(new Hull(corners), low, high - low);
    }

    // How far from the area's origin a point of a range's area can lie, at most: the sum of its sides and offsets
    // (each of a point's coordinates is within one of them).
    public static float AreaReach(SkillMetadataRange range) =>
        range.Distance + range.Width + range.EndWidth + range.Height + range.RangeAdd.Length() + range.RangeOffset.Length();

    // Whether an attack's area meets the object's box. A range of no shape meets nothing.
    public static bool Meets(FieldVibrateEntity vibrate, in Prism area, SkillMetadataRange range) {
        if (range.Type == SkillRegion.None) {
            return false;
        }
        // An object with no size (a marker stone) has no box: the area meets it when it holds the object's position.
        return ObjectBox(vibrate) is { } box ? area.Intersects(box) : area.Contains(vibrate.Position);
    }

    // The objects an npc's attack is sent for: those of the field near enough (AreaReach and the box's own reach from
    // the caster's position), not hidden by their group, whose box the attack's area meets.
    public static List<FieldVibrateEntity> Met(ReadOnlySpan<FieldVibrateEntity> vibrates, Vector3 caster, in Prism area,
                                               SkillMetadataRange range, Func<string, bool> hidden) {
        var met = new List<FieldVibrateEntity>();
        float reach = AreaReach(range);
        foreach (FieldVibrateEntity vibrate in vibrates) {
            if (Vector3.Distance(vibrate.Position, caster) > reach + vibrate.ShapeDimensions.Length()
                || hidden(vibrate.Id.Id) || !Meets(vibrate, area, range)) {
                continue;
            }
            met.Add(vibrate);
        }
        return met;
    }

    // A convex footprint: the hull of the given points, counter-clockwise (monotone chain).
    private sealed class Hull : Polygon {
        public override Vector2[] Points { get; }

        public Hull(Vector2[] points) {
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
            Points = hull[..Math.Max(1, count - 1)];
        }

        private static float Cross(Vector2 o, Vector2 a, Vector2 b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);
    }
}
