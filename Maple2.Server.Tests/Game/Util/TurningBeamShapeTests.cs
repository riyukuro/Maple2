using System;
using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Game.Util;

// Papulatus' turning lasers (KR 50100764 front and back, 50100765 left and right): 40 attack points, ten straight ones
// and thirty turned 3 degrees more each, up to 90. Each point hits the beam where it stands at that point, 150 wide
// through the boss, and nothing beside it.
public class TurningBeamShapeTests {
    private static readonly Vector3 Boss = new(1000, 2000, 300);

    private static readonly object[] Beams = [
        // width, distance, add.y, the beam's direction at no turn (facing 0 looks along -y)
        new object[] { 150f, 3000f, 3000f, 90f },
        new object[] { 6000f, 75f, 75f, 0f },
    ];

    private static SkillMetadataAttack Point(float width, float distance, float behind, int point) {
        var range = new SkillMetadataRange(SkillRegion.Box, distance, 330, width, 0, point < 10 ? 0 : -3 * (point - 9), new Vector3(0, behind, 0),
            default, IncludeCasterType.Exclude, ApplyTargetType.Hostile, SkillTargetType.Target);
        var arrow = new SkillMetadataArrow(Overlap: false, Explosion: false, RayPhysXTest: false, NonTarget: SkillTargetType.Owner,
            BounceType: BounceType.None, BounceCount: 0, BounceRadius: 0, BounceOverlap: false,
            Collision: default, CollisionAdd: default, RayType: 0);
        var damage = new SkillMetadataDamage(1, 1, 0, 0, false, 0, 0, false, null);
        return new SkillMetadataAttack("p" + point, 0, 50, 0, 0, 0, 0, [], null, range, arrow, damage, [], []);
    }

    // A player's shape around the boss at an angle (degrees, from +x) and a distance.
    private static Prism Player(float degrees, float away) {
        float radians = degrees * MathF.PI / 180;
        return new Prism(new Circle(new Vector2(Boss.X + away * MathF.Cos(radians), Boss.Y + away * MathF.Sin(radians)), 10), Boss.Z, 150);
    }

    [TestCaseSource(nameof(Beams))]
    public void EachPointHitsOnlyItsBeam(float width, float distance, float behind, float straight) {
        foreach (float facing in new[] { 0f, 45f, 200f }) {
            for (int point = 0; point < 40; point++) {
                Prism beam = Point(width, distance, behind, point).GetPrism(Boss, facing);
                float along = straight + facing + (point < 10 ? 0 : -3 * (point - 9));
                foreach (float away in new[] { 600f, 1500f, 2800f }) {
                    // Off the beam by its half width, the player's 10 and 15 more.
                    float beside = MathF.Asin(100 / away) * 180 / MathF.PI;
                    Assert.Multiple(() => {
                        Assert.That(beam.Intersects(Player(along, away)), Is.True, $"facing {facing} point {point} at {away}, on the beam");
                        Assert.That(beam.Intersects(Player(along + 180, away)), Is.True, $"facing {facing} point {point} at {away}, on its other arm");
                        foreach (float off in new[] { beside, -beside, 45, 90, 135, 180 - beside, 180 + beside }) {
                            Assert.That(beam.Intersects(Player(along + off, away)), Is.False, $"facing {facing} point {point} at {away}, {off} beside");
                        }
                    });
                }
            }
        }
    }
}
