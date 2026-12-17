using System;
using System.Collections.Generic;
using System.Numerics;
using Maple2.Model.Game.Field;
using Maple2.Model.Validators;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Validators;

// The wall of a gate that closes a passage (PassageGateRules), on a block floor (top 900) with the gate's pillars as
// boxes: the shape of the Cusp of Life gates (a corridor 750 wide, the gate between two pillars).
public class PassageGateRulesTests {
    private static IEnumerable<(int, int, int)> Floor => NpcGroundTests.Cells(-14, 14, -14, 14, 5);

    // Two pillars from x 375 to 450 on each side, from y y0 to y1, up to 1300.
    private static FieldCollision Corridor(float y0 = -75, float y1 = 75) => new(Floor, [
        FieldCollisionTests.Box(new Vector3(-450, y0, 900), new Vector3(-375, y1, 1300)),
        FieldCollisionTests.Box(new Vector3(375, y0, 900), new Vector3(450, y1, 1300)),
    ], []);

    private static readonly PassageGateRules.Wall Wall = new(new Vector2(-405, 0), new Vector2(405, 0), 700, 1300);

    // A Cusp gate: friendly, the Dummy model, its bar shown, no AI. A monster, a story marker with no bar, and a
    // guarded machine with an AI (the Aetherine Spectrometer) are not.
    [TestCase("Dummy", 1, true, false, true)]
    [TestCase("Dummy", 0, true, false, false)]
    [TestCase("Dummy", 1, false, false, false)]
    [TestCase("Dummy", 1, true, true, false)]
    [TestCase("guard_model", 1, true, false, false)]
    public void IsCandidate_AFriendlyBarredDummyWithoutAi(string model, int friendly, bool showsHpBar, bool hasAi, bool expected) {
        Assert.That(PassageGateRules.IsCandidate(model, friendly, showsHpBar, hasAi), Is.EqualTo(expected));
    }

    // A gate turned 180 between the pillars closes the corridor along x, into the pillars by EndOverlap, from 200
    // under its floor to 400 over it.
    [Test]
    public void FindWall_BetweenTwoPillars_SpansThePassage() {
        PassageGateRules.Wall? wall = PassageGateRules.FindWall(Corridor(), new Vector3(0, 0, 899), 180);

        Assert.That(wall, Is.Not.Null);
        Assert.Multiple(() => {
            Assert.That(MathF.Min(wall!.Value.A.X, wall.Value.B.X), Is.EqualTo(-405).Within(2));
            Assert.That(MathF.Max(wall.Value.A.X, wall.Value.B.X), Is.EqualTo(405).Within(2));
            Assert.That(wall.Value.A.Y, Is.EqualTo(0).Within(0.01f));
            Assert.That(wall.Value.B.Y, Is.EqualTo(0).Within(0.01f));
            Assert.That(wall.Value.Bottom, Is.EqualTo(700).Within(0.01f));
            Assert.That(wall.Value.Top, Is.EqualTo(1300).Within(0.01f));
        });
    }

    // The inner Cusp gates stand 75 in front of their pillars (on top of a ramp): the wall stands at the pillars,
    // where the passage is narrowest (the retail monsters stop there).
    [Test]
    public void FindWall_PillarsBehindTheGate_StandsAtThePillars() {
        PassageGateRules.Wall? wall = PassageGateRules.FindWall(Corridor(40, 110), new Vector3(0, 0, 899), 180);

        Assert.That(wall, Is.Not.Null);
        Assert.That(wall!.Value.A.Y, Is.EqualTo(75).Within(0.01f));
        Assert.That(wall.Value.Length, Is.EqualTo(810).Within(4));
    }

    // A guarded object in the open (an engine, a core) closes nothing.
    [Test]
    public void FindWall_InTheOpen_None() {
        Assert.Multiple(() => {
            Assert.That(PassageGateRules.FindWall(new FieldCollision(Floor, [], []), new Vector3(0, 0, 899), 180), Is.Null);
            Assert.That(PassageGateRules.FindWall(new FieldCollision(), new Vector3(0, 0, 899), 180), Is.Null);
        });
    }

    // A guarded object wider than the way beside it (the bridge pillar 29000402, 550 wide, by a 148 wide neck) is
    // what the way leads to: no wall. The passage is measured without the wall's EndOverlap (750 here, the wall 810).
    [TestCase(150f, true)]
    [TestCase(780f, false)]
    [TestCase(900f, false)]
    public void GateWall_OnlyWhenThePassageIsWiderThanTheBody(float bodyWidth, bool walled) {
        Assert.That(PassageGateRules.GateWall(Corridor(), new Vector3(0, 0, 899), 180, bodyWidth).HasValue, Is.EqualTo(walled));
    }

    // A walk through the wall ends StandOff short of it, from either side.
    [TestCase(300f, -300f, 50f)]
    [TestCase(-300f, 300f, -50f)]
    [TestCase(300f, 60f, 60f)]
    public void Clip_AWalkIntoTheWall_StopsShortOfIt(float fromY, float toY, float endY) {
        Vector3 end = PassageGateRules.Clip(new Vector3(100, fromY, 899), new Vector3(100, toY, 899), [Wall]);

        Assert.That(end.Y, Is.EqualTo(endY).Within(0.01f));
        Assert.That(end.X, Is.EqualTo(100).Within(0.01f));
    }

    // Already at the wall, a walk on into it stays where it is; a walk away, along the corridor past the wall's ends,
    // on another floor, or with no wall goes its whole way.
    [Test]
    public void Clip_WalksTheWallDoesNotHold() {
        Assert.Multiple(() => {
            Assert.That(PassageGateRules.Clip(new Vector3(0, 40, 899), new Vector3(0, -100, 899), [Wall]), Is.EqualTo(new Vector3(0, 40, 899)));
            Assert.That(PassageGateRules.Clip(new Vector3(0, 40, 899), new Vector3(0, 300, 899), [Wall]), Is.EqualTo(new Vector3(0, 300, 899)));
            Assert.That(PassageGateRules.Clip(new Vector3(600, 300, 899), new Vector3(600, -300, 899), [Wall]), Is.EqualTo(new Vector3(600, -300, 899)));
            Assert.That(PassageGateRules.Clip(new Vector3(0, 300, 1499), new Vector3(0, -300, 1499), [Wall]), Is.EqualTo(new Vector3(0, -300, 1499)));
            Assert.That(PassageGateRules.Clip(new Vector3(0, 300, 899), new Vector3(0, -300, 899), []), Is.EqualTo(new Vector3(0, -300, 899)));
        });
    }

    // The straight way to a target beyond the wall crosses it; one on the same side, or past the wall's ends, does not.
    [TestCase(0f, 300f, 0f, -300f, true)]
    [TestCase(0f, 300f, 200f, 100f, false)]
    [TestCase(600f, 300f, 600f, -300f, false)]
    public void Crosses_TheStraightWayThroughTheWall(float x0, float y0, float x1, float y1, bool expected) {
        Assert.That(PassageGateRules.Crosses(Wall, new Vector3(x0, y0, 899), new Vector3(x1, y1, 899)), Is.EqualTo(expected));
    }
}
