using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Game;

// MS2SafeZone markers: where the server uses them, and that it never uses one to put a player farther away than the
// point it replaces.
public class SafeZoneRulesTests {
    private static Ms2SafeZone Zone(float x, float y, float z = 0) => new(new Vector3(x, y, z), Vector3.Zero, true);

    [Test]
    public void Nearest_IsTheClosestUsableZone() {
        Ms2SafeZone[] zones = [Zone(1000, 0), Zone(100, 0), Zone(50, 0)];

        Assert.Multiple(() => {
            Assert.That(SafeZoneRules.Nearest(zones, Vector3.Zero), Is.SameAs(zones[2]));
            Assert.That(SafeZoneRules.Nearest(zones, Vector3.Zero, position => position.X > 60), Is.SameAs(zones[1]));
            Assert.That(SafeZoneRules.Nearest(zones, Vector3.Zero, _ => false), Is.Null);
            Assert.That(SafeZoneRules.Nearest([], Vector3.Zero), Is.Null);
            Assert.That(SafeZoneRules.Nearest(null, Vector3.Zero), Is.Null);
        });
    }

    [Test]
    public void ReviveZone_NeedsToBeCloserThanEverySpawn() {
        Ms2SafeZone[] zones = [Zone(100, 0)];
        Vector3 death = Vector3.Zero;

        Assert.Multiple(() => {
            Assert.That(SafeZoneRules.ReviveZone(zones, [new Vector3(300, 0, 0)], death), Is.SameAs(zones[0]));
            Assert.That(SafeZoneRules.ReviveZone(zones, [new Vector3(300, 0, 0), new Vector3(100, 0, 0)], death), Is.Null, "equally close");
            Assert.That(SafeZoneRules.ReviveZone(zones, [new Vector3(300, 0, 0), new Vector3(0, 50, 0)], death), Is.Null, "a spawn is closer");
            Assert.That(SafeZoneRules.ReviveZone(zones, [], death), Is.SameAs(zones[0]), "no enabled spawn: the zone is all there is");
            Assert.That(SafeZoneRules.ReviveZone([], [new Vector3(300, 0, 0)], death), Is.Null);
        });
    }

    [Test]
    public void FallReturnZone_OnlyWhereThereIsNoGroundToReturnTo() {
        Ms2SafeZone[] zones = [Zone(100, 0)];
        Vector3 ground = new(500, 500, 0);

        Assert.Multiple(() => {
            Assert.That(SafeZoneRules.FallReturnZone(zones, ground, true, Vector3.Zero), Is.Null, "a usable last ground stays");
            Assert.That(SafeZoneRules.FallReturnZone(zones, Vector3.Zero, true, Vector3.Zero), Is.SameAs(zones[0]), "never reported");
            Assert.That(SafeZoneRules.FallReturnZone(zones, ground, false, Vector3.Zero), Is.SameAs(zones[0]), "not standable");
            Assert.That(SafeZoneRules.FallReturnZone([], ground, false, Vector3.Zero), Is.Null);
        });
    }
}
