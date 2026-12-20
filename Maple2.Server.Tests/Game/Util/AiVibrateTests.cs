using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Maple2.Model.Game.Field;
using Maple2.Model.Metadata.FieldEntity;
using Maple2.Tools.VectorMath;
using Maple2.PacketLib.Tools;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.Util;

// showVibrate shows a hidden vibrate group, hideVibrateAll hides the shown objects again.
public class AiVibrateTests {
    private static FieldVibrateEntity Rock(string id, int group, int index = 0) =>
        new(new FieldEntityId(1, (ulong) index + 1, id), new Vector3(10, 20, 30), new Vector3(0, 0, 90), 1f,
            new BoundingBox3(new Vector3(-75, -75, 0), new Vector3(75, 75, 150)), 5, 3000, index, group);

    private static AiVibrate Field() => new([Rock("a1", 1), Rock("a2", 1), Rock("b1", 2), Rock("plain", 0), Rock("", 3)]);

    [Test]
    public void GroupObjectsStartHidden() {
        Assert.That(Field().Hidden, Is.EquivalentTo(new[] { "a1", "a2", "b1" }));
    }

    [Test]
    public void ShowShowsOnlyTheGroupOnce() {
        AiVibrate vibrate = Field();
        Assert.Multiple(() => {
            Assert.That(vibrate.Show(1), Is.EqualTo(new[] { "a1", "a2" }));
            Assert.That(vibrate.Show(1), Is.Empty);
            Assert.That(vibrate.Show(0), Is.Empty);
            Assert.That(vibrate.Show(9), Is.Empty);
            Assert.That(vibrate.Hidden, Is.EqualTo(new[] { "b1" }));
        });
    }

    [Test]
    public void HideAllHidesTheShownOnes() {
        AiVibrate vibrate = Field();
        vibrate.Show(2);
        vibrate.Show(1);
        Assert.Multiple(() => {
            Assert.That(vibrate.HideAll(), Is.EquivalentTo(new[] { "a1", "a2", "b1" }));
            Assert.That(vibrate.HideAll(), Is.Empty);
            Assert.That(vibrate.Hidden, Is.EquivalentTo(new[] { "a1", "a2", "b1" }));
            Assert.That(vibrate.Show(1), Is.EqualTo(new[] { "a1", "a2" }));
        });
    }

    private static FieldVibrateEntity Pillar(int defence, int brokenTick, int resetTimer) =>
        Rock("pillar", 0) with { BreakDefense = defence, BreakTick = brokenTick, ResetTimer = resetTimer };

    // A breaking hit keeps the object broken for its brokenTick, then its resetTimer: the official server sends it
    // nothing before brokenTick + resetTimer (no 3000 ms floor: brokenTick 500 with resetTimer 10500 is sent again from 11000 ms).
    [TestCase(6000, 12000, ExpectedResult = 18000)]
    [TestCase(11000, 0, ExpectedResult = 11000)]
    [TestCase(500, 10500, ExpectedResult = 11000)]
    [TestCase(1000, 0, ExpectedResult = 1000)]
    public long BreakingHitKeepsTheObjectBroken(int brokenTick, int resetTimer) {
        AiVibrate vibrate = Field();
        FieldVibrateEntity pillar = Pillar(80, brokenTick, resetTimer);
        vibrate.Hit(pillar, 95, 1000);
        long broken = 0;
        for (long tick = 1000; vibrate.IsBroken("pillar", tick); tick++) {
            broken++;
        }
        return broken;
    }

    // An offence not above the defence only shakes the object, and one with no brokenTick never breaks.
    [TestCase(80, 6000)]
    [TestCase(20, 0)]
    public void HitThatDoesNotBreakKeepsNothing(int defence, int brokenTick) {
        AiVibrate vibrate = Field();
        vibrate.Hit(Pillar(defence, brokenTick, 1000), 80, 1000);
        Assert.That(vibrate.IsBroken("pillar", 1000), Is.False);
    }

    private static FieldVibrateEntity Breakable(FieldVibrateEntity rock) =>
        rock with { BreakDefense = 80, BreakTick = 6000, ResetTimer = 4000 };

    // Hiding an object ends its broken state, as the client's HideVibrate restores its rest pose and holds it: once
    // shown again it stands and takes a Vibrate at once. An object that was not shown (no group, or still hidden) is
    // not hidden again and stays broken.
    [Test]
    public void HideAllEndsTheBrokenStateOfTheShownOnes() {
        AiVibrate vibrate = Field();
        vibrate.Show(1);
        vibrate.Hit(Breakable(Rock("a1", 1)), 95, 1000);
        vibrate.Hit(Breakable(Rock("plain", 0)), 95, 1000);
        vibrate.Hit(Breakable(Rock("b1", 2)), 95, 1000);
        Assert.That(vibrate.IsBroken("a1", 1000), Is.True);
        vibrate.HideAll();
        Assert.Multiple(() => {
            Assert.That(vibrate.IsBroken("a1", 1000), Is.False, "hidden");
            Assert.That(vibrate.IsBroken("plain", 1000), Is.True, "no group");
            Assert.That(vibrate.IsBroken("b1", 1000), Is.True, "still hidden");
        });
        vibrate.Show(1);
        Assert.That(vibrate.IsBroken("a1", 1000), Is.False, "shown again");
    }

    // Showing an object ends its broken state, as the client's ShowVibrate drops it onto its place standing; the
    // objects of other groups keep theirs.
    [Test]
    public void ShowEndsTheBrokenStateOfTheGroup() {
        AiVibrate vibrate = Field();
        vibrate.Hit(Breakable(Rock("a1", 1)), 95, 1000);
        vibrate.Hit(Breakable(Rock("b1", 2)), 95, 1000);
        vibrate.Show(1);
        Assert.Multiple(() => {
            Assert.That(vibrate.IsBroken("a1", 1000), Is.False, "shown");
            Assert.That(vibrate.IsBroken("b1", 1000), Is.True, "another group");
        });
    }

    // The map data keeps the hideGroupId after the break fields.
    [Test]
    public void MapDataKeepsTheGroup() {
        var structure = new FieldAccelerationStructure();
        var writer = new ByteWriter();
        structure.WriteTo(Rock("rock", 7, 4), writer);
        var reader = new ByteReader(writer.Buffer, 0);
        var entity = (FieldVibrateEntity) structure.ReadEntity(reader);
        Assert.Multiple(() => {
            Assert.That(entity.HideGroupId, Is.EqualTo(7));
            Assert.That(entity.VibrateIndex, Is.EqualTo(4));
            Assert.That(entity.BreakDefense, Is.EqualTo(5));
            Assert.That(entity.BreakTick, Is.EqualTo(3000));
            Assert.That(entity.Id.Id, Is.EqualTo("rock"));
            Assert.That(reader.Position, Is.EqualTo(writer.Length));
        });
    }

    // CSceneStateGame::OnShowVibrate / OnHideVibrate read one string: the object's entity name.
    [TestCase(true)]
    [TestCase(false)]
    public void PacketsSendTheName(bool show) {
        ByteWriter writer = show ? VibratePacket.Show("rock") : VibratePacket.Hide("rock");
        var reader = new ByteReader(writer.Buffer, 0);
        Assert.Multiple(() => {
            Assert.That(reader.Read<SendOp>(), Is.EqualTo(show ? SendOp.ShowVibrate : SendOp.HideVibrate));
            Assert.That(reader.ReadString(), Is.EqualTo("rock"));
            Assert.That(reader.Position, Is.EqualTo(writer.Length));
        });
    }
}
