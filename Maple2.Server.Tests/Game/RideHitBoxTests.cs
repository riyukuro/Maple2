using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game;

// While a player rides, its hit box is the ride's (PCBase::vfunc_26, pcbase.cpp:969-974), width by depth around the
// position and height high from the ride's <collision> (Ridee::vfunc_10, ridee.cpp:454-458). Every player hit test
// (SkillUtils.HitShape: attack areas, the target pool, npc shots) and a shot's aim height take it. The box is posed at
// the ride's facing and <basic scale> (GameObject::vfunc_50, CBoxCollision::vfunc_3).
public class RideHitBoxTests {
    private TestGameSession test = null!;
    private GameSession session => test.Session;

    internal static RideMetadata Ride(RideMetadataCollision? collision) => new(50600269, "", new RideMetadataBasic(RideOnType.Default, 0, 0, 0, false, 0, 1),
        new RideMetadataSpeed(1, 0, 0, 0), new Dictionary<BasicAttribute, long>(), collision);

    // A battle ride's box, 160 wide, 350 high.
    internal static readonly RideMetadataCollision Wide = new(160f, 350f, 160f, false);

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        session.Ride = new RideManager(session);
    }

    private void Mount(RideMetadata metadata, int ownerId) => Mount(test, metadata, ownerId);

    // Puts the test's player on a ride the given owner rides (its own object id: the player rides it).
    internal static void Mount(TestGameSession test, RideMetadata metadata, int ownerId) {
        test.Session.Ride ??= new RideManager(test.Session);
        Item item = test.Store(TestGameSession.Metadata(50600001));
        test.Session.Ride.Ride = new Ride(ownerId, metadata, new RideOnActionDefault(metadata.Id, 1, item));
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

    // A 10 by 10 area 50 high whose centre is offset from the player.
    private Prism AreaAt(Vector2 offset, float lift = 0) {
        Vector3 position = session.Player.Position;
        return new Prism(new Rectangle(new Vector2(position.X, position.Y) + offset, 10, 10, 0), position.Z + lift, 50);
    }

    private void Face(float yaw) => session.Player.Rotation = new Vector3(0, 0, yaw);

    [Test]
    public void ANonSquareRide_TurnsWithTheRidersFacing() {
        // 300 wide (across the facing), 100 deep (along it).
        Mount(Ride(new RideMetadataCollision(300f, 100f, 100f, false)), session.Player.ObjectId);
        IActor player = session.Player;
        Prism alongX = AreaAt(new Vector2(120, 0)), alongY = AreaAt(new Vector2(0, 120));

        Face(0);
        Assert.Multiple(() => {
            Assert.That(alongX.Intersects(SkillUtils.HitShape(player)), Is.True, "yaw 0, 120 along x: inside the width");
            Assert.That(alongY.Intersects(SkillUtils.HitShape(player)), Is.False, "yaw 0, 120 along y: outside the depth");
        });
        Face(90);
        Assert.Multiple(() => {
            Assert.That(alongX.Intersects(SkillUtils.HitShape(player)), Is.False, "yaw 90, 120 along x: outside the depth");
            Assert.That(alongY.Intersects(SkillUtils.HitShape(player)), Is.True, "yaw 90, 120 along y: inside the width");
        });

        // Off the axes: the width runs across the facing the server keeps for the player, the depth along it.
        Face(45);
        Vector3 front3 = session.Player.Transform.FrontAxis;
        Vector2 front = Vector2.Normalize(new Vector2(front3.X, front3.Y));
        var across = new Vector2(-front.Y, front.X);
        Assert.Multiple(() => {
            Assert.That(AreaAt(across * 120).Intersects(SkillUtils.HitShape(player)), Is.True, "yaw 45, 120 across the facing");
            Assert.That(AreaAt(-across * 120).Intersects(SkillUtils.HitShape(player)), Is.True, "yaw 45, 120 across the other way");
            Assert.That(AreaAt(front * 120).Intersects(SkillUtils.HitShape(player)), Is.False, "yaw 45, 120 ahead");
            Assert.That(AreaAt(front * 45).Intersects(SkillUtils.HitShape(player)), Is.True, "yaw 45, 45 ahead");
        });
    }

    [Test]
    public void ThePcBox_TurnsWithTheFacing() {
        // An area from 45 to 55 along x: outside the 70 by 70 box facing an axis (35), inside its corner facing 45 degrees (49.5).
        Prism area = AreaAt(new Vector2(50, 0));
        Face(0);
        Assert.That(area.Intersects(SkillUtils.HitShape(session.Player)), Is.False, "yaw 0");
        Face(45);
        Assert.That(area.Intersects(SkillUtils.HitShape(session.Player)), Is.True, "yaw 45");
    }

    // A pitched box turns about its width after the facing (M = rotZ(yaw) * rotX(pitch), CBoxCollision::vfunc_3,
    // boxcollision.cpp:53-59): at +90 degrees the height lies along -y and the depth stands up; pitch 0 keeps the
    // upright box.
    [Test]
    public void APitchedRide_TiltsItsBoxAboutItsWidth() {
        // 100 wide, 50 high, 300 deep, at the origin facing yaw 0 (depth along y).
        var ride = new RideMetadataCollision(100f, 50f, 300f, false);
        IPrism Box(float pitch, float yaw = 0) => NpcProjectileRules.PlayerBox(Vector3.Zero, yaw, ride, pitch);
        Prism Area(float x, float y, float z) => new(new Rectangle(new Vector2(x, y), 10, 10, 0), z, 10);
        IPrism upright = NpcProjectileRules.PlayerBox(Vector3.Zero, 0, ride);
        Assert.Multiple(() => {
            Assert.That(Box(0), Is.TypeOf<Prism>(), "pitch 0, the upright prism");
            Assert.That(((Polygon) Box(0).Polygon).Points, Is.EqualTo(((Polygon) upright.Polygon).Points), "pitch 0, footprint");
            Assert.That(Box(0).Height, Is.EqualTo(new Maple2.Tools.Collision.Range(0f, 50f)), "pitch 0, height");
            Assert.That(Box(1e-8f), Is.TypeOf<Prism>(), "below the client's epsilon");
            Assert.That(Box(1e-6f), Is.TypeOf<PitchedBox>(), "past the client's epsilon");

            Assert.That(Area(0, 0, 120).Intersects(Box(0)), Is.False, "pitch 0, 120 up");
            Assert.That(Area(0, 0, 120).Intersects(Box(90)), Is.True, "pitch 90, 120 up: the depth stands");
            Assert.That(Area(0, 120, 0).Intersects(Box(0)), Is.True, "pitch 0, 120 along the depth");
            Assert.That(Area(0, 120, 0).Intersects(Box(90)), Is.False, "pitch 90, 120 along the depth");
            // rotX: y' = y cos - z sin, so +90 lays the height along -y and -90 along +y.
            Assert.That(Area(0, -30, 0).Intersects(Box(90)), Is.True, "pitch +90, 30 behind");
            Assert.That(Area(0, 30, 0).Intersects(Box(90)), Is.False, "pitch +90, 30 ahead");
            Assert.That(Area(0, 30, 0).Intersects(Box(-90)), Is.True, "pitch -90, 30 ahead");
            Assert.That(Area(0, -30, 0).Intersects(Box(-90)), Is.False, "pitch -90, 30 behind");
            // Yaw after pitch: facing 90 turns the pitched height (-y) to +x. Pitch after the yaw would lay it along
            // -y and the depth along x.
            Assert.That(Area(30, 0, 0).Intersects(Box(90, 90)), Is.True, "yaw 90 pitch 90, 30 along +x");
            Assert.That(Area(-30, 0, 0).Intersects(Box(90, 90)), Is.False, "yaw 90 pitch 90, 30 along -x");
            // The PC box (70 by 70, 150 high) tilts the same way.
            Assert.That(Area(0, -100, 0).Intersects(NpcProjectileRules.PlayerBox(Vector3.Zero, 0)), Is.False, "PC box, pitch 0");
            Assert.That(Area(0, -100, 0).Intersects(NpcProjectileRules.PlayerBox(Vector3.Zero, 0, null, 90)), Is.True, "PC box, pitch 90");
        });

        // A tall ride (100 by 100, 300 high) at 45 degrees leans back over -y: its side's corners are (-35, -35),
        // (35, 35), (-177, 247) and (-247, 177) in (y, z). High up it is far behind the feet, low down just behind.
        var tall = new RideMetadataCollision(100f, 300f, 100f, false);
        IPrism leaning = NpcProjectileRules.PlayerBox(Vector3.Zero, 0, tall, 45);
        Assert.Multiple(() => {
            Assert.That(Area(0, -180, 200).Intersects(leaning), Is.True, "high, 180 behind");
            Assert.That(Area(0, 0, 200).Intersects(leaning), Is.False, "high, over the feet");
            Assert.That(Area(0, -35, -30).Intersects(leaning), Is.True, "low, 35 behind, below the feet");
            Assert.That(Area(0, 20, -30).Intersects(leaning), Is.False, "low, 20 ahead");
            Assert.That(Area(0, 0, 260).Intersects(leaning), Is.False, "above its top corner");
            Assert.That(leaning.Height.Min, Is.EqualTo(-35.355f).Within(0.01f), "lowest corner");
            Assert.That(leaning.Height.Max, Is.EqualTo(247.487f).Within(0.01f), "highest corner");
            Assert.That(leaning.Contains(new Vector3(0, -180, 220)), Is.True, "contains a point high behind");
            Assert.That(leaning.Contains(new Vector3(0, 0, 220)), Is.False, "not a point high over the feet");
            Assert.That(leaning.Contains(new Vector3(49, -35, -30)), Is.True, "contains a point near the width's edge");
            Assert.That(leaning.Contains(new Vector3(51, -35, -30)), Is.False, "not past the width");
        });

        // HitShape takes the pitch from the player's Rotation.X (a server move's rotation): at 60 the depth's front
        // rises, so an area 40 ahead and 120 up is inside.
        Mount(Ride(ride), session.Player.ObjectId);
        Vector3 position = session.Player.Position;
        var up = new Prism(new Rectangle(new Vector2(position.X, position.Y + 40), 10, 10, 0), position.Z + 120, 50);
        Face(0);
        Assert.That(up.Intersects(SkillUtils.HitShape(session.Player)), Is.False, "player, pitch 0");
        session.Player.Rotation = new Vector3(60, 0, 0);
        Assert.That(up.Intersects(SkillUtils.HitShape(session.Player)), Is.True, "player, pitch 60");
        Assert.That(SkillUtils.HitShape(session.Player).Intersects(up), Is.True, "player, pitch 60, from the box's side");
    }

    [Test]
    public void AScaledRide_ScalesItsBox() {
        Prism side = AreaAt(new Vector2(90, 0)), high = AreaAt(Vector2.Zero, 150);
        Mount(Ride(new RideMetadataCollision(100f, 100f, 100f, false)), session.Player.ObjectId);
        Assert.Multiple(() => {
            Assert.That(side.Intersects(SkillUtils.HitShape(session.Player)), Is.False, "scale 1, 90 to the side");
            Assert.That(high.Intersects(SkillUtils.HitShape(session.Player)), Is.False, "scale 1, 150 up");
            Assert.That(SkillUtils.HitHeight(session.Player), Is.EqualTo(100f), "scale 1, height");
        });
        Mount(Ride(new RideMetadataCollision(100f, 100f, 100f, false, 2f)), session.Player.ObjectId);
        Assert.Multiple(() => {
            Assert.That(side.Intersects(SkillUtils.HitShape(session.Player)), Is.True, "scale 2, 90 to the side");
            Assert.That(high.Intersects(SkillUtils.HitShape(session.Player)), Is.True, "scale 2, 150 up");
            Assert.That(SkillUtils.HitHeight(session.Player), Is.EqualTo(200f), "scale 2, height");
        });
        Mount(Ride(new RideMetadataCollision(100f, 100f, 100f, false, 0.5f)), session.Player.ObjectId);
        Assert.That(AreaAt(new Vector2(40, 0)).Intersects(SkillUtils.HitShape(session.Player)), Is.False, "scale 0.5, 40 to the side");
    }

    // Each consumer of the hit box takes the ride's: a hit 70 off centre lands on the wide ride and not on foot.
    [Test]
    public void APlayerHit_IsCheckedAgainstTheRideBox() {
        Assert.That(SkillHitRules.Reaches(SideArea(), session.Player, 0), Is.False, "on foot");
        Mount(Ride(Wide), session.Player.ObjectId);
        Assert.That(SkillHitRules.Reaches(SideArea(), session.Player, 0), Is.True, "mounted");
    }

    [Test]
    public void AShotStep_TouchesTheRideBox() {
        Assert.That(NpcProjectileRules.StepTouches(SideArea(), session.Player), Is.False, "on foot");
        Mount(Ride(Wide), session.Player.ObjectId);
        Assert.That(NpcProjectileRules.StepTouches(SideArea(), session.Player), Is.True, "mounted");
    }

    [Test]
    public void ASplash_TakesAMountedCasterByTheRideBox() {
        Assert.That(FieldManager.AreaHasCaster([SideArea()], session.Player), Is.False, "on foot");
        Mount(Ride(Wide), session.Player.ObjectId);
        Assert.That(FieldManager.AreaHasCaster([SideArea()], session.Player), Is.True, "mounted");
    }

    [Test]
    public void APassenger_TakesTheOwnersRideBox() {
        // The owner is not on the field here, so the box stands where the passenger is.
        Mount(Ride(Wide), session.Player.ObjectId + 1);
        Assert.That(SideArea().Intersects(SkillUtils.HitShape(session.Player)), Is.True);
    }

    // The ride's owner on the field: a player 500 along x from the passenger, facing 90.
    private FieldPlayer OwnerOnField() {
        var owner = (FieldPlayer) RuntimeHelpers.GetUninitializedObject(typeof(FieldPlayer));
        GC.SuppressFinalize(owner);
        typeof(Actor<Player>).GetField("<Transform>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(owner, new Transform());
        typeof(Actor<Player>).GetField("<ObjectId>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(owner, session.Player.ObjectId + 1);
        owner.Position = session.Player.Position + new Vector3(500, 0, 0);
        owner.Rotation = new Vector3(0, 0, 90);
        session.Field!.Players[owner.ObjectId] = owner;
        return owner;
    }

    [Test]
    public void APassenger_TakesTheOwnersRideBox_WhereTheOwnerIs() {
        FieldPlayer owner = OwnerOnField();
        // 300 wide (across the facing), 100 deep: facing 90, the width runs along y.
        Mount(Ride(new RideMetadataCollision(300f, 100f, 100f, false)), owner.ObjectId);
        Face(0);
        IActor passenger = session.Player;
        Assert.Multiple(() => {
            Assert.That(AreaAt(new Vector2(500, 120)).Intersects(SkillUtils.HitShape(passenger)), Is.True, "120 across the owner's facing");
            Assert.That(AreaAt(new Vector2(620, 0)).Intersects(SkillUtils.HitShape(passenger)), Is.False, "120 ahead of the owner");
            Assert.That(AreaAt(Vector2.Zero).Intersects(SkillUtils.HitShape(passenger)), Is.False, "where the passenger stands");
        });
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
