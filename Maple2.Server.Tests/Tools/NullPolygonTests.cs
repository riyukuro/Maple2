using System.Numerics;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Tools;

// IPolygon.Null has no points: it is the shape of an attack without a range (SkillUtils.GetPrism), whose height range is
// 0 to 0, so a target standing across z 0 is tested against it. That threw an IndexOutOfRangeException, its text an
// ArgumentOutOfRangeException.
public class NullPolygonTests {
    private static readonly IPolygon[] Shapes = [
        new Rectangle(Vector2.Zero, 100, 100, 0),
        new Trapezoid(Vector2.Zero, 100, 100, 100, 0),
        new Circle(Vector2.Zero, 100),
        new HoleCircle(new Vector2(10, 0), 1, 100),
        IPolygon.Null,
    ];

    [TestCaseSource(nameof(Shapes))]
    public void MeetsNothing(IPolygon shape) {
        Assert.That(IPolygon.Null.Intersects(shape), Is.False);
        Assert.That(shape.Intersects(IPolygon.Null), Is.False);
        Assert.That(new Prism(IPolygon.Null, 0, 0).Intersects(new Prism(shape, -10, 100)), Is.False);
    }
}
