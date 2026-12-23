using System;
using System.Numerics;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Validators;

// The values of a home ball (HomeAction 7) the client can send (HomeBallRules).
public class HomeBallRulesTests {
    [TestCase(950, 8.67f, 2.81f, true, Description = "the largest seen in recorded play")]
    [TestCase(19200, 500, 100, true)]
    [TestCase(19201, 0, 0, false)]
    [TestCase(-19201, 0, 0, false)]
    [TestCase(0, 501, 0, false)]
    [TestCase(0, 0, 101, false)]
    [TestCase(float.NaN, 0, 0, false)]
    [TestCase(0, float.PositiveInfinity, 0, false)]
    public void AMove(float position, float speed, float turn, bool sent) {
        Assert.That(HomeBallRules.IsMove(new Vector3(0, position, 0), new Vector3(speed, 0, 0), new Vector3(0, 0, turn)), Is.EqualTo(sent));
    }

    // Every direction a kick can have, and the same force made a little larger.
    [Test]
    public void AKick_IsAUnitDirectionWithTheLift() {
        Assert.Multiple(() => {
            for (int yaw = 0; yaw < 360; yaw += 15) {
                for (int pitch = -90; pitch <= 90; pitch += 15) {
                    float y = yaw * MathF.PI / 180f, p = pitch * MathF.PI / 180f;
                    var direction = new Vector3(MathF.Cos(p) * MathF.Cos(y), MathF.Cos(p) * MathF.Sin(y), MathF.Sin(p));
                    Vector3 force = (direction + new Vector3(0, 0, 0.75f)) * 1500f;
                    Assert.That(HomeBallRules.IsHit(force, direction), Is.True, $"{yaw} {pitch}");
                    Assert.That(HomeBallRules.IsHit((direction * 1.05f + new Vector3(0, 0, 0.75f)) * 1500f, direction), Is.False, $"force {yaw} {pitch}");
                    Assert.That(HomeBallRules.IsHit(force, direction * 1.05f), Is.False, $"direction {yaw} {pitch}");
                }
            }
            Assert.That(HomeBallRules.IsHit(new Vector3(0, 0, 1125), default), Is.True, "no direction");
            Assert.That(HomeBallRules.IsHit(new Vector3(float.NaN, 0, 0), default), Is.False);
        });
    }
}
