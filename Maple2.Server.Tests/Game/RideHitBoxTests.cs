using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;

namespace Maple2.Server.Tests.Game;

// While a player rides, its hit box is the ride's (PCBase::vfunc_26, pcbase.cpp:969-974), width by depth around the
// position and height high from the ride's <collision> (Ridee::vfunc_10, ridee.cpp:454-458). Every player hit test
// (SkillUtils.HitShape: attack areas, the target pool, npc shots) and a shot's aim height take it.
public class RideHitBoxTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    private static RideMetadata Ride(RideMetadataCollision? collision) => new(50600269, "", new RideMetadataBasic(RideOnType.Default, 0, 0, 0, false, 0, 1),
        new RideMetadataSpeed(1, 0, 0, 0), new Dictionary<BasicAttribute, long>(), collision);

    // A battle ride's box, 160 wide, 350 high.
    private static readonly RideMetadataCollision Wide = new(160f, 350f, 160f, false);

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        session.Ride = new RideManager(session);
    }

    private void Mount(RideMetadata metadata, int ownerId) {
        Item item = test.Store(TestGameSession.Metadata(50600001));
        session.Ride.Ride = new Ride(ownerId, metadata, new RideOnActionDefault(metadata.Id, 1, item));
    }

    // A 10 by 10 area 50 high whose centre is 70 to the side of the player: outside the PC box (35 to a side), inside
    // the wide ride's (80).
    private Prism SideArea() {
        Vector3 position = session.Player.Position;
        return new Prism(new Rectangle(new Vector2(position.X + 70, position.Y), 10, 10, 0), position.Z, 50);
    }

    [Test]
    public void AHit70OffCentre_LandsOnAWideRide_AndIsRefusedOnFoot() {
        IActor player = session.Player;
        Prism area = SideArea();
        Assert.Multiple(() => {
            Assert.That(area.Intersects(SkillUtils.HitShape(player)), Is.False, "on foot");
            Assert.That(area.Filter(new[] { player }).Count(), Is.Zero, "on foot, target pool");
            Assert.That(SkillUtils.HitHeight(player), Is.EqualTo(150f), "on foot, height");
        });

        Mount(Ride(Wide), session.Player.ObjectId);
        Assert.Multiple(() => {
            Assert.That(area.Intersects(SkillUtils.HitShape(player)), Is.True, "mounted");
            Assert.That(area.Filter(new[] { player }).Single(), Is.SameAs(player), "mounted, target pool");
            Assert.That(new[] { area }.Filter(new[] { player }).Single(), Is.SameAs(player), "mounted, area list");
            // A shot aims at the middle of the ride's box.
            Assert.That(SkillUtils.HitHeight(player), Is.EqualTo(350f), "mounted, height");
        });

        // Off the ride, the PC box again.
        session.Ride.Ride = null;
        Assert.That(area.Intersects(SkillUtils.HitShape(player)), Is.False, "dismounted");
    }

    [Test]
    public void APassenger_TakesTheOwnersRideBox() {
        Mount(Ride(Wide), session.Player.ObjectId + 1);
        Assert.That(SideArea().Intersects(SkillUtils.HitShape(session.Player)), Is.True);
    }

    [Test]
    public void ABoxAboveThePcBox_HitsOnlyATallRide() {
        Vector3 position = session.Player.Position;
        var high = new Prism(new Rectangle(new Vector2(position.X, position.Y), 10, 10, 0), position.Z + 300, 20);
        Assert.That(high.Intersects(SkillUtils.HitShape(session.Player)), Is.False, "on foot");
        Mount(Ride(Wide), session.Player.ObjectId);
        Assert.That(high.Intersects(SkillUtils.HitShape(session.Player)), Is.True, "mounted");
    }

    [Test]
    public void ARideWithoutABox_LeavesThePcBox() {
        Mount(Ride(null), session.Player.ObjectId);
        Assert.Multiple(() => {
            Assert.That(SideArea().Intersects(SkillUtils.HitShape(session.Player)), Is.False);
            Assert.That(SkillUtils.HitHeight(session.Player), Is.EqualTo(150f));
        });
    }
}
