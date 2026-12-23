using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Common;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Util;
using Maple2.Tools.Collision;
using Maple2.Tools.VectorMath;

namespace Maple2.Server.Tests.Game.Util;

// Where a target packet's objects may stand (Skill sub 1): the client's region writer (FUN_141464d00) searches the
// range at the owner's position turned to the owner's facing, its arrow writer (FUN_141465b30) the arrow's collision
// box over one step. The bounds are chosen here (SkillHitRules). Before, the server checked no object's place and no
// packet's facing or step.
public class SkillTargetShapeTests {
    private static SkillMetadataAttack Region(SkillRegion type, float distance, float width) {
        var range = new SkillMetadataRange(type, distance, 100, width, width, 0, default, default, IncludeCasterType.Exclude,
            ApplyTargetType.Hostile, SkillTargetType.None);
        var arrow = new SkillMetadataArrow(Overlap: false, Explosion: false, RayPhysXTest: false, NonTarget: SkillTargetType.Owner,
            BounceType: BounceType.None, BounceCount: 0, BounceRadius: 0, BounceOverlap: false,
            Collision: default, CollisionAdd: default, RayType: 0);
        var damage = new SkillMetadataDamage(1, 1, 0, 0, false, 0, 0, false, null);
        return new SkillMetadataAttack("Attack_01", 0, 5, 0, 0, 0, 0, [], null, range, arrow, damage, [], []);
    }

    private static SkillMetadataArrow Arrow(BounceType bounceType = BounceType.Pierce, int bounceCount = 1, float bounceRadius = 0) {
        return new SkillMetadataArrow(Overlap: false, Explosion: false, RayPhysXTest: false, NonTarget: SkillTargetType.Owner,
            BounceType: bounceType, BounceCount: bounceCount, BounceRadius: bounceRadius, BounceOverlap: false,
            Collision: new Vector3(50, 50, 50), CollisionAdd: default, RayType: 0);
    }

    private static MagicPath Path(float velocity, float distance) {
        return new MagicPath(Align: false, AlignHeight: 0, Rotate: true, IgnoreAdjust: false, ExplosionByDestroy: false,
            CatmullRom: false, IgnorePhysXTestInitPosition: false, IgnoreCancelAtSpawnTime: false,
            Direction: Vector3.UnitY, FireOffset: default, FireFixed: default, ControlValue0: default,
            ControlValue1: default, ControlEndOffsetValue: default, TraceTargetOffset: false,
            TraceTargetDuration: 0, Velocity: velocity, Distance: distance, RotateZDegree: 0, LifeTime: 0, DelayTime: 0,
            SpawnTime: 0, DestroyTime: 0, ControlRate: 0, LookAtType: 0, PiercingAttackInterval: 0,
            PiercingAttackMaxTargetCount: 0, NonTargetMoveDistance: 0, MoveEndHoldDuration: 0);
    }

    // A mob's shape: a circle of radius 25, 100 high, standing at x, y.
    private static Prism Mob(float x, float y, float z = 0) => new(new Circle(new Vector2(x, y), 25), z, 100);

    [Test]
    public void RegionAreaIsTheRangeAtThePlayerGrownByTheMargin() {
        // A cylinder of radius 300 at the player (1000, 1000): a mob 400 away is in (300 + 150 + its 25), one 500
        // away is not, nor one 400 away from where the client claims it stood.
        SkillMetadataAttack attack = Region(SkillRegion.Cylinder, 300, 0);
        var player = new Vector3(1000, 1000, 0);
        Prism area = SkillHitRules.RegionArea(attack, player, 0);
        Assert.That(area.Intersects(Mob(1400, 1000)), Is.True);
        Assert.That(area.Intersects(Mob(1000, 1500)), Is.False);
        Assert.That(SkillHitRules.RegionArea(attack, new Vector3(0, 0, 0), 0).Intersects(Mob(1400, 1000)), Is.False);
        Assert.That(area.Intersects(Mob(1400, 1000, 400)), Is.False, "far above");
    }

    // A region packet of a cast moved by key: the client searched the box or frustum its key move deeper (KR 10200172,
    // frustum 450 with keyMove 600), so a mob at depth 800 is in only with the key held. Before, the region check took
    // no reach and refused the hit as Outside.
    [Test]
    public void RegionAreaReachesTheKeyMoveFarther() {
        SkillMetadataAttack attack = Region(SkillRegion.Frustum, 450, 150);
        attack = attack with {
            Range = attack.Range with { EndWidth = 450, RangeAdd = new Vector3(0, 100, 0) },
            Arrow = attack.Arrow with { NonTarget = SkillTargetType.None },
        };
        var motion = new SkillMetadataMotionProperty("Berserker_BloodSlash_01_A", 1, 0, false, KeyMove: 600);
        Vector2 ahead = attack.GetPrism(Vector3.Zero, 0).Polygon.Contains(0, 200) ? Vector2.UnitY : -Vector2.UnitY;
        float held = SkillUtils.KeyMoveReach(motion, attack.Arrow, 0, new Vector3(ahead, 0));
        float still = SkillUtils.KeyMoveReach(motion, attack.Arrow, 0, Vector3.Zero);
        Assert.Multiple(() => {
            Assert.That(SkillHitRules.RegionArea(attack, Vector3.Zero, 0, held).Intersects(Mob(ahead.X * 800, ahead.Y * 800)), Is.True, "key held");
            Assert.That(SkillHitRules.RegionArea(attack, Vector3.Zero, 0, still).Intersects(Mob(ahead.X * 800, ahead.Y * 800)), Is.False, "no key");
            Assert.That(SkillHitRules.RegionArea(attack, Vector3.Zero, 0, held).Intersects(Mob(ahead.X * 1300, ahead.Y * 1300)), Is.False, "past the reach and margin");
        });
    }

    [Test]
    public void RegionAreaTurnsWithTheFacing() {
        // A box 300 ahead and 150 wide: a mob 400 ahead is in, one 400 behind is not; turned around, the other way.
        SkillMetadataAttack attack = Region(SkillRegion.Box, 300, 150);
        Vector2 ahead = attack.GetPrism(Vector3.Zero, 0).Polygon.Contains(0, 200) ? Vector2.UnitY : -Vector2.UnitY;
        Prism area = SkillHitRules.RegionArea(attack, Vector3.Zero, 0);
        Assert.That(area.Intersects(Mob(ahead.X * 400, ahead.Y * 400)), Is.True);
        Assert.That(area.Intersects(Mob(-ahead.X * 400, -ahead.Y * 400)), Is.False);
        Prism turned = SkillHitRules.RegionArea(attack, Vector3.Zero, 180);
        Assert.That(turned.Intersects(Mob(-ahead.X * 400, -ahead.Y * 400)), Is.True);
        Assert.That(area.Intersects(Mob(400, 0)), Is.False, "beside it");
    }

    [Test]
    public void RegionFacingIsNearTheCastOrTheSyncedFacing() {
        Assert.That(SkillHitRules.FacingNear(80, 0, 0), Is.True, "the KMS2 bound is 79");
        Assert.That(SkillHitRules.FacingNear(350, 10, 10), Is.True, "across 0");
        Assert.That(SkillHitRules.FacingNear(179, 0, 0), Is.False);
        // 10200232 turns while cast: the facing strays from the cast's but stays near the synced one.
        Assert.That(SkillHitRules.FacingNear(179, 0, 150), Is.True);
        Assert.That(SkillHitRules.FacingNear(-90, 180, 180), Is.True, "negative degrees");
    }

    [Test]
    public void ArrowAreaIsTheStepsCollisionBox() {
        // A step from (0, 0) to (0, 100) with a 50 wide box, grown by 150.
        Prism area = SkillHitRules.ArrowArea(Arrow(), Vector3.Zero, new Vector3(0, 100, 0), Vector3.UnitY);
        Assert.That(area.Intersects(Mob(0, 150)), Is.True);
        Assert.That(area.Intersects(Mob(150, 50)), Is.True, "beside the step, inside the margin");
        Assert.That(area.Intersects(Mob(400, 50)), Is.False);
        Assert.That(area.Intersects(Mob(0, 600)), Is.False, "ahead of the step");
        // A step that does not move, with an upright axis: a box along y, not none.
        Prism still = SkillHitRules.ArrowArea(Arrow(), Vector3.Zero, Vector3.Zero, Vector3.UnitZ);
        Assert.That(still.Intersects(Mob(0, 50)), Is.True);
    }

    [Test]
    public void ArrowStepAndReachStayInsideThePaths() {
        MagicPath[] paths = [Path(500, 800)];
        float velocity = SkillHitRules.Velocity(paths);
        Assert.That(velocity, Is.EqualTo(500));
        // In no time at all 0.15 s of the path and the margin; an arrow may be turned away faster, a curve is flown faster.
        Assert.That(SkillHitRules.ArrowSpeed(paths), Is.EqualTo(600).Within(0.1f));
        Assert.That(SkillHitRules.ArrowSpeed([Path(500, 800) with { ControlValue0 = Vector3.One }]), Is.EqualTo(1000));
        Assert.That(SkillHitRules.ArrowSpeed(null), Is.EqualTo(0));
        Assert.That(SkillHitRules.ArrowLimit(600, 0), Is.EqualTo(240).Within(0.1f));
        Assert.That(SkillHitRules.ArrowLimit(600, 1000), Is.EqualTo(840).Within(0.1f));
        // The reach: the path's 800 and the margin from the cast.
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 900, 0), Vector3.Zero, Arrow(), paths, Vector3.Zero), Is.False);
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1000, 0), Vector3.Zero, Arrow(), paths, Vector3.Zero), Is.True);
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1000, 0), Vector3.Zero, Arrow(), null, Vector3.Zero), Is.False, "no path");
        // A chain of 2 links of radius 500 reaches 1000 further (10300071).
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1900, 0), Vector3.Zero, Arrow(BounceType.Chain, 2, 500), paths, Vector3.Zero), Is.False);
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 2000, 0), Vector3.Zero, Arrow(BounceType.Chain, 2, 500), paths, Vector3.Zero), Is.True);
        // A range bounce starts its links where the one before hit, too.
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1400, 0), Vector3.Zero, Arrow(BounceType.Range, 1, 500), paths, Vector3.Zero), Is.False);
        // A non-targeted arrow flies its nonTargetMoveDistance.
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1400, 0), Vector3.Zero, Arrow(), [Path(500, 800) with { NonTargetMoveDistance = 1300 }], Vector3.Zero), Is.False);
    }

    private static Vector3 At(float y) => new(0, y, 0);

    // An arrow declared at 0, at 1000 a second: 150 and the margin of 150 more than its time.
    private static SkillHitBudget Declared(params long[] arrows) {
        var budget = new SkillHitBudget();
        Assert.That(budget.TakePoint(0, 0, held: false, count: arrows.Length, tick: 0), Is.True);
        foreach (long arrow in arrows) {
            budget.Declare(arrow, 0, 0, 0);
        }
        return budget;
    }

    [Test]
    public void AnArrowsStepEndsWhereItCanHaveFlownTo() {
        SkillHitBudget budget = Declared(1, 2);
        Assert.That(budget.TakeStep(9, At(0), At(10), 0, 1000).Lost, Is.True, "not declared");
        // The first step, 100 ms after the attack point: 400 at most.
        SkillHitBudget.ArrowStep step = budget.TakeStep(1, At(0), At(390), 100, 1000);
        Assert.That((step.End, step.Over, step.Lost), Is.EqualTo((At(390), 0f, false)));
        step = budget.TakeStep(2, At(0), At(3000), 100, 1000);
        Assert.That(step.End.Y, Is.EqualTo(400).Within(0.1f), "cut");
        Assert.That(step.Over, Is.EqualTo(2600).Within(0.1f));
        // From where it was cut, not from where the client put it: 100 ms on it is at 800 at most.
        Assert.That(budget.TakeStep(2, At(3000), At(3010), 200, 1000).Lost, Is.True, "starts out of reach");
        Assert.That(budget.TakeStep(2, At(700), At(900), 200, 1000).End.Y, Is.EqualTo(800).Within(0.1f));
        Assert.That(budget.TakeStep(2, At(800), At(9000), 200, 0).End, Is.EqualTo(At(9000)), "no path moves");
    }

    [Test]
    public void ALostStepLeavesTheArrowToItsTime() {
        SkillHitBudget budget = Declared(1);
        Assert.That(budget.TakeStep(1, At(0), At(100), 0, 1000).Over, Is.EqualTo(0));
        Assert.That(budget.TakeStep(1, At(2000), At(2050), 100, 1000).Lost, Is.True);
        Assert.That(budget.TakeStep(1, At(2000), At(2050), 1700, 1000).Over, Is.EqualTo(0), "it can be there by now");
    }

    [Test]
    public void WithLogTheStepStaysAsTheClientPutIt() {
        SkillHitBudget budget = Declared(1);
        SkillHitBudget.ArrowStep step = budget.TakeStep(1, At(0), At(3000), 0, 1000, refuse: false);
        Assert.That((step.End, step.Lost), Is.EqualTo((At(3000), false)));
        Assert.That(step.Over, Is.EqualTo(2700).Within(0.1f), "logged");
        Assert.That(budget.TakeStep(1, At(3000), At(3100), 10, 1000, refuse: false).Over, Is.EqualTo(0), "from there");
    }

    [Test]
    public void LagAndFrameHitchesCutNoStep() {
        // A pierce at 1000 a second hits at 500 and 2.0 s later at 2500; the first packet was held for those 2 s, so both
        // come at once: 300 without the time held up, which the lag allowance has. Five arrows of one cast do so together.
        SkillHitBudget budget = Declared(1, 2, 3, 4, 5);
        var lag = new ArrowLag();
        for (long arrow = 1; arrow <= 5; arrow++) {
            Assert.That(budget.TakeStep(arrow, At(450), At(500), 2500, 1000, lag).Over, Is.EqualTo(0));
        }
        for (long arrow = 1; arrow <= 5; arrow++) {
            Assert.That(budget.TakeStep(arrow, At(2450), At(2500), 2500, 1000, lag).Over, Is.EqualTo(0), $"arrow {arrow}");
        }
        // A frame hitch of 1.5 s: one step of 1500, and the server's clock went on as long.
        budget = Declared(1);
        Assert.That(budget.TakeStep(1, At(0), At(1500), 1500, 1000).Over, Is.EqualTo(0));
    }

    [Test]
    public void ArrowLagDoesNotCarryAClientThatIsAlwaysFast() {
        var lag = new ArrowLag();
        Assert.That(lag.TryDraw(2100, 0), Is.False, "more than one hold-up");
        Assert.That(lag.TryDraw(2000, 0), Is.True);
        Assert.That(lag.TryDraw(2000, 999), Is.True, "the same hold-up");
        int taken = 0;
        for (long now = 1000; now < 21000; now += 100) {
            taken += lag.TryDraw(1000, now) ? 1 : 0;
        }
        Assert.That(taken, Is.LessThanOrEqualTo(20), "two of twenty seconds");
    }

    [TestCase(null, true)]
    [TestCase("", true)]
    [TestCase("enforce", true)]
    [TestCase(" LOG ", false)]
    [TestCase("off", false)]
    [TestCase("0", false)]
    [TestCase("false", false)]
    public void ArrowChecksRefuseUnlessSetToLog(string? value, bool refuse) {
        Assert.That(ArrowCheckSetting.Parse(value), Is.EqualTo(refuse));
    }

    [Test]
    public void ReachFollowsFixedStartsAndAReturningBoomerang() {
        MagicPath[] paths = [Path(500, 800)];
        // A path that fires from a fixed world point starts there, not at the cast (magicdata.cpp:1411): not checked.
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 5000, 0), Vector3.Zero, Arrow(), [paths[0] with { FireFixed = new Vector3(0, 5000, 0) }], Vector3.Zero), Is.False);
        // A boomerang's way back homes on its owner, who ran 1500 on: its point near the owner is in reach.
        Vector3 owner = new(0, 1500, 0);
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1600, 0), Vector3.Zero, Arrow(BounceType.Boomerang, 2), paths, owner), Is.False);
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 2600, 0), Vector3.Zero, Arrow(), paths, owner), Is.True);
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 2600, 0), Vector3.Zero, Arrow(BounceType.Boomerang, 2), paths, owner), Is.True);
    }

    [Test]
    public void ReachStartsWhereTheArrowSpawns() {
        // A dash shot: the motion carries the player 300 on before the arrow spawns at the fire node
        // (magicdata.cpp:1408), and the arrow flies its full 800: reach + 300 from the cast, in reach of the owner.
        MagicPath[] paths = [Path(500, 800)];
        Vector3 owner = new(0, 300, 0);
        Vector3 point = new(0, 1100, 0);
        Assert.That(SkillHitRules.ReachTooFar(point, Vector3.Zero, Arrow(), paths, owner), Is.False);
        Assert.That(SkillHitRules.ArrowRefusal(point, Vector3.Zero, owner, Arrow(), paths), Is.EqualTo(HitRefusal.None));
        // A backstep shot: the player steps 300 back, the arrow flies forward from there.
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, -1100, 0), Vector3.Zero, Arrow(), paths, new Vector3(0, -300, 0)), Is.False);
        // Past reach of both the cast and the owner.
        Assert.That(SkillHitRules.ReachTooFar(new Vector3(0, 1400, 0), Vector3.Zero, Arrow(), paths, owner), Is.True);
    }

    [Test]
    public void ArrowImpactFollowsItsPathsReach() {
        // The impact bound (3 times the range distance, or it and 750) holds a region; an arrow's impact is its
        // step's last point, held by its paths' reach: a fixed start far from the cast, a boomerang back at its owner.
        SkillMetadataAttack region = Region(SkillRegion.Box, 500, 100);
        SkillMetadataAttack arrow = region with { AttackMethodType = 1, Arrow = Arrow(BounceType.Boomerang, 2) };
        MagicPath[] paths = [Path(500, 800)];
        Vector3 owner = new(0, 1500, 0);
        Assert.That(SkillHitRules.ImpactRefused(new Vector3(0, 1600, 0), Vector3.Zero, owner, region, paths), Is.True, "a region");
        Assert.That(SkillHitRules.ImpactRefused(new Vector3(0, 1600, 0), Vector3.Zero, owner, arrow, paths), Is.False, "back at the owner");
        Assert.That(SkillHitRules.ImpactRefused(new Vector3(0, 3000, 0), Vector3.Zero, owner, arrow, paths), Is.True);
        Assert.That(SkillHitRules.ImpactRefused(new Vector3(0, 5000, 0), Vector3.Zero, Vector3.Zero, arrow,
            [paths[0] with { FireFixed = new Vector3(0, 5000, 0) }]), Is.False, "a fixed start");
        Assert.That(SkillHitRules.ImpactRefused(new Vector3(0, 1600, 0), Vector3.Zero, owner, arrow, null), Is.True, "no path");
    }

    [Test]
    public void RegionStandsAtTheOwnerPositionThePacketCarries() {
        // The client's region writer searches around the owner's position it sends (magicdata.cpp:1831); the
        // server takes it when it is near its own player position.
        Vector3 player = new(0, 0, 0);
        Assert.That(SkillHitRules.RegionCentre(new Vector3(0, 200, 0), player), Is.EqualTo(new Vector3(0, 200, 0)));
        Assert.That(SkillHitRules.RegionCentre(new Vector3(0, 2000, 0), player), Is.EqualTo(player), "too far: the server's");
        // The client syncs right before it writes (magicdata.cpp:1840): past 300 the server's position stands in.
        Assert.That(SkillHitRules.RegionCentre(new Vector3(0, 300, 0), player), Is.EqualTo(new Vector3(0, 300, 0)));
        Assert.That(SkillHitRules.RegionCentre(new Vector3(0, 450, 0), player), Is.EqualTo(player));
    }

    // A region buff's box (applyTarget 5, as the cube skills') is the client's box, which the client builds from the
    // range alone (CSkillCollisionManager::GetCached; CBoxCollision::vfunc_4 runs add.y behind to the distance ahead
    // and add.z below to the height above). The data centres a box by its add.y: 70000002 (KR, 44,041 cube placements:
    // distance 50, add.y 50, width 100, height 70) covers its cube, 50 either way. 70000005 (distance 150, add.y 50)
    // reaches 150 ahead and 50 behind; 70003001 (distance 900, no add.y) runs 900 ahead only; 35010010 (height 200,
    // add.z 200) reaches from 200 below to 200 above. Before, every such box was centred, its height from the origin up.
    [Test]
    public void ARegionBuffBoxIsTheClientsBox() {
        Prism Box(float distance, float addY, float width, float height, float addZ = 0) {
            SkillMetadataAttack attack = Region(SkillRegion.Box, distance, width);
            attack = attack with { Range = attack.Range with { Height = height, RangeAdd = new Vector3(0, addY, addZ), ApplyTarget = ApplyTargetType.RegionBuff } };
            return attack.GetRegionPrism(Vector3.Zero, 0);
        }
        Vector2 ahead = Region(SkillRegion.Box, 300, 150).GetPrism(Vector3.Zero, 0).Polygon.Contains(0, 200) ? Vector2.UnitY : -Vector2.UnitY;
        Vector3 At(float along, float z = 10) => new(ahead * along, z);

        Prism cube = Box(50, 50, 100, 70);
        Prism attackDown = Box(150, 50, 150, 150);
        Prism strong = Box(900, 0, 150, 150);
        Prism tall = Box(75, 75, 150, 200, 200);
        Assert.Multiple(() => {
            Assert.That(cube.Contains(At(45)) && cube.Contains(At(-45)), Is.True, "70000002 either way");
            Assert.That(cube.Contains(At(55)) || cube.Contains(At(-55)), Is.False, "70000002 past its cube");
            Assert.That(attackDown.Contains(At(140)) && attackDown.Contains(At(-45)), Is.True, "70000005 150 ahead, 50 behind");
            Assert.That(attackDown.Contains(At(-60)), Is.False, "70000005 past 50 behind");
            Assert.That(strong.Contains(At(850)), Is.True, "70003001 900 ahead");
            Assert.That(strong.Contains(At(-50)), Is.False, "70003001 nothing behind");
            Assert.That(tall.Contains(At(0, -150)) && tall.Contains(At(0, 190)), Is.True, "35010010 200 below to 200 above");
            Assert.That(tall.Contains(At(0, 250)), Is.False, "35010010 over its height");
        });
    }

    // A NaN or infinite position compares false with every distance, so it passed every reach check: a cast sent at
    // NaN let a later impact land anywhere on the map, and a breakable broke from anywhere. The client writes only
    // finite positions (stateskill.cpp:1376, :2110; magicdata.cpp:1163, :1851-1853, :1961-1963).
    [Test]
    public void NonFinitePositionsAreAlwaysTooFar() {
        var nan = new Vector3(float.NaN, 0, 0);
        var inf = new Vector3(0, float.PositiveInfinity, 0);
        var far = new Vector3(10000, 10000, 0);
        MagicPath[] paths = [Path(500, 800)];
        SkillMetadataAttack attack = Region(SkillRegion.Box, 300, 100);
        Assert.Multiple(() => {
            Assert.That(SkillHitRules.CastTooFar(nan, Vector3.Zero, sinceSyncMs: 0), Is.True, "cast, fresh sync");
            Assert.That(SkillHitRules.CastTooFar(inf, Vector3.Zero, sinceSyncMs: 5000), Is.True, "cast, old sync");
            Assert.That(SkillHitRules.CastTooFar(Vector3.Zero, Vector3.Zero, sinceSyncMs: 0), Is.False);
            Assert.That(SkillHitRules.PointMoved(nan, Vector3.Zero), Is.True, "point");
            Assert.That(SkillHitRules.PointMoved(Vector3.Zero, nan), Is.True, "point's cast");
            Assert.That(SkillHitRules.ImpactTooFar(far, nan, 300), Is.True, "impact's cast");
            Assert.That(SkillHitRules.ImpactTooFar(nan, Vector3.Zero, 300), Is.True, "impact");
            Assert.That(SkillHitRules.ReachTooFar(far, nan, Arrow(), paths, Vector3.Zero), Is.True, "arrow's cast");
            Assert.That(SkillHitRules.ReachTooFar(nan, Vector3.Zero, Arrow(), paths, Vector3.Zero), Is.True, "arrow point");
            Assert.That(SkillHitRules.ReachTooFar(nan, Vector3.Zero, Arrow(), null, Vector3.Zero), Is.True, "arrow point, no path");
            Assert.That(SkillHitRules.BreakableTooFar(far, nan, nan, attack, null, null), Is.True, "breakable");
            Assert.That(SkillHitRules.BreakableTooFar(Vector3.Zero, Vector3.Zero, Vector3.Zero, attack, null, null), Is.False);
        });
    }

    // An arrow's hit looks for walls each time: only boxes its ray meets, and nothing is allocated for it.
    [Test]
    public void TheBoxesOfAStep_AreThoseItsRayMeets_AndCostNoMemory() {
        static FieldBoxColliderEntity Box(string id, ushort group, bool fluid) => new(new FieldEntityId(0, 0, id), Vector3.Zero, Vector3.Zero, 1f,
            new BoundingBox3(new Vector3(-75, -75, 0), new Vector3(75, 75, 150)), new Vector3(150, 150, 150), false, fluid, MapAttribute.grass, group);
        var map = new FieldAccelerationStructure();
        map.AddEntities(new Dictionary<Vector3S, List<FieldEntity>> {
            [new Vector3S(0, 0, 0)] = [Box("wall", 9, false), Box("whitebox", 7, false), Box("water", 0, true), Box("prop", 0, false)],
        }, new Vector3S(0, 0, 0), new Vector3S(4, 4, 4), [], 0);
        Vector3 from = new(0, -200, 50), to = new(0, 200, 50);
        Assert.That(SkillHitRules.StepBoxes(map, from, to).Select(box => box.Id.Id).Distinct(), Is.EquivalentTo(new[] { "wall", "prop" }));

        SkillHitRules.StepBlocker(from, to, SkillHitRules.StepBoxes(map, from, to).Standing(null, 0));
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 100; i++) {
            SkillHitRules.StepBlocker(from, to, SkillHitRules.StepBoxes(map, from, to).Standing(null, 0));
        }
        Assert.That(GC.GetAllocatedBytesForCurrentThread() - before, Is.Zero);
    }
}
