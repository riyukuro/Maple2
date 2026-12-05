using System.Numerics;
using Maple2.Model.Metadata;

namespace Maple2.Server.Game.Util;

// The guide of a magicControl cast (SkillMetadataMagicControl, GuideObject type 2): where the server makes it, how far
// its owner may steer it, how long its cast's magic lives and how far from it a hit may be.
public static class MagicControlRules {
    // The client's magic stands at the guide and faces its direction each tick while the guide is there
    // (CMagic::FUN_1414607e0, magicdata.cpp:1565). Chosen here: its hits may come this long after the guide's duration.
    public const long MagicEndMs = 1000;
    // Chosen here: slack for the positions the guide's syncs carry, which the packet rounds to whole units (Vector3S).
    public const float MoveSlack = 1f;

    // Where the guide is made: the cast position moved by the magic path's fire offset turned to the cast's direction
    // (x to the right, y forward), on the cast's own z: the client steers a guide only while it keeps the z it was made
    // on (StateSkillMagicControl::vfunc_3, stateskillmagiccontrol.cpp:85). Chosen here: no retail packets of a type 2
    // guide are known.
    public static Vector3 GuidePosition(Vector3 cast, Vector3 direction, Vector3 fireOffset) {
        Vector3 forward = Forward(direction);
        var right = new Vector3(forward.Y, -forward.X, 0);
        Vector3 position = cast + forward * fireOffset.Y + right * fireOffset.X;
        return position with { Z = cast.Z };
    }

    // The planar unit vector of a direction; +y without one.
    public static Vector3 Forward(Vector3 direction) {
        var planar = new Vector2(direction.X, direction.Y);
        if (planar.LengthSquared() < 1e-6f || !float.IsFinite(planar.X) || !float.IsFinite(planar.Y)) {
            return Vector3.UnitY;
        }
        planar = Vector2.Normalize(planar);
        return new Vector3(planar.X, planar.Y, 0);
    }

    // A guide position its owner's client can reach (StateSkillMagicControl::vfunc_3): planar distance from the origin
    // under maxDistance and the origin's z. A guide whose maxDistance is 0 never moves (CSkillMagicControlGuide::vfunc_125,
    // cubecraft_1.cpp:1370), as on KMS2's data, so only its origin is taken.
    public static bool MoveAllowed(Vector3 origin, Vector3 to, float maxDistance) {
        if (!float.IsFinite(to.X) || !float.IsFinite(to.Y) || !float.IsFinite(to.Z)) {
            return false;
        }
        if (MathF.Abs(to.Z - origin.Z) > MoveSlack) {
            return false;
        }
        float planar = Vector2.Distance(new Vector2(origin.X, origin.Y), new Vector2(to.X, to.Y));
        return maxDistance <= 0 ? planar <= MoveSlack : planar < maxDistance + MoveSlack;
    }

    // Whether the server places the cast attack's actionSkill regions at the guide when the guide ends. On enable 2 the
    // client sends no hit and no splash for the guide's magic: the fill returns for it (CMagic::FUN_141461bd0,
    // magicdata.cpp:2067), so it never pierces or stops a ray, and its end sends a cube path only with explosionByDestroy
    // (magicdata.cpp:1151), which the KMS2 row lacks. Enable 1 (the GMS2 rows: bounceType 3) keeps its piercing splash on
    // the client, so the server fires none. KMS2's data has one enable 2 skill: Ion Cannon 10600211, actionSkill 10600212.
    // At the end, not the make: the magic stands at the guide until the guide is taken off
    // (CSkillMagicControlGuide::vfunc_128 ends its magics, cubecraft_1.cpp:1356), and a magic's splash comes at its end.
    public static bool FiresAtEnd(SkillMetadataMagicControl? control) => control is { Enable: 2 };

    // How long the cast's magic may live: the guide's duration, then MagicEndMs.
    public static long HoldMs(SkillMetadataMagicControl control) =>
        (long) MathF.Ceiling(MathF.Max(0, control.Duration) * 1000) + MagicEndMs;

    // A guided magic's hit is taken near its guide, not near the cast: the magic stands at the guide. Chosen here: its
    // arrow's collision box and twice TargetMargin around the guide's position.
    public static bool HitTooFar(Vector3 point, Vector3 guide, SkillMetadataArrow arrow) {
        float reach = (arrow.Collision + arrow.CollisionAdd).Length() + 2 * SkillHitRules.TargetMargin;
        return !float.IsFinite(point.X) || !float.IsFinite(point.Y) || !float.IsFinite(point.Z)
               || Vector3.Distance(point, guide) > reach;
    }
}
