using System.Numerics;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;

namespace Maple2.Server.Tests.Game;

// MS2SafeZone markers: where the server uses them. They only fill in where the map gives no other point: a revive on a
// map without an enabled player spawn, a fall return without ground to go back to.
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

    // The Zakum altar (02000207): its one safe zone stands on the boss arena floor, its player spawn on the entry ledge. A
    // death in the arena is closer to the zone, and still revives at the spawn.
    [Test]
    public void ReviveZone_KeepsAnEnabledSpawn_EvenWhenAZoneIsCloser() {
        Ms2SafeZone[] zakum = [Zone(-1800, -1650, 3450)];
        Vector3 entryLedge = new(-3600, -1687, 3838.3057f);
        Vector3 arena = new(0, -1650, 1800);
        Assume.That(Vector3.Distance(zakum[0].Position, arena), Is.LessThan(Vector3.Distance(entryLedge, arena)));

        Assert.That(SafeZoneRules.ReviveZone(zakum, [entryLedge], arena), Is.Null);
    }

    // A map with zones and no enabled player spawn revives at the nearest usable zone.
    [Test]
    public void ReviveZone_WithoutAnEnabledSpawn_IsTheNearestZone() {
        Ms2SafeZone[] zones = [Zone(900, 0), Zone(100, 0)];
        Vector3 death = Vector3.Zero;

        Assert.Multiple(() => {
            Assert.That(SafeZoneRules.ReviveZone(zones, [], death), Is.SameAs(zones[1]));
            Assert.That(SafeZoneRules.ReviveZone(zones, [], death, position => position.X > 500), Is.SameAs(zones[0]), "off the mesh");
            Assert.That(SafeZoneRules.ReviveZone(zones, [new Vector3(5000, 0, 0)], death), Is.Null, "a far enabled spawn still comes first");
            Assert.That(SafeZoneRules.ReviveZone([], [], death), Is.Null);
            Assert.That(SafeZoneRules.ReviveZone(null, [], death), Is.Null);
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
