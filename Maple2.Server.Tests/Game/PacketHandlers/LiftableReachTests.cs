using System.Numerics;
using System.Reflection;
using Maple2.Model.Common;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Model.Metadata;
using Maple2.Model.Validators;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// Liftable 1: the client lifts only an object within its ActionDistance (150 by default; KR sets 120 or 150), from
// the action key (actionkeyobject.cpp:1320). The server lifted any liftable of the field from anywhere. The object
// is made up.
public class LiftableReachTests {
    private const string EntityId = "liftablereachtest0000000000000001";

    private static (TestGameSession Test, FieldLiftable Liftable) Start(Vector3 player, int count = 3, Vector3? at = null, int regenTime = 0) {
        var test = new TestGameSession();
        test.Start();
        FieldManager field = test.Session.Field!;
        FieldInfo liftables = typeof(FieldManager).GetField("fieldLiftables", BindingFlags.Instance | BindingFlags.NonPublic)!;
        if (liftables.GetValue(field) == null) {
            liftables.SetValue(field, System.Activator.CreateInstance(liftables.FieldType));
        }
        FieldLiftable liftable = field.AddLiftable(EntityId, new Liftable(30000001, count, 0, regenTime, 60000, "0", "", "0", "0", false,
            at ?? new Vector3(1000, 0, 0), Vector3.Zero))!;
        test.Session.Player.Position = player;
        test.Session.HeldCube = null;
        test.TakeSent();
        return (test, liftable);
    }

    private static void Pickup(TestGameSession test) {
        new LiftableHandler().Handle(test.Session, TestGameSession.Packet(writer => {
            writer.WriteByte(1);
            writer.WriteString(EntityId);
        }));
    }

    [Test]
    public void ALiftableAtThePlayer_IsLifted() {
        (TestGameSession test, FieldLiftable liftable) = Start(new Vector3(900, 0, 0));
        Pickup(test);
        Assert.Multiple(() => {
            Assert.That(test.Session.HeldCube, Is.Not.Null);
            Assert.That(liftable.Count, Is.EqualTo(2));
        });
    }

    [Test]
    public void ALiftableAcrossTheField_IsNotLifted() {
        (TestGameSession test, FieldLiftable liftable) = Start(Vector3.Zero);
        Pickup(test);
        Assert.Multiple(() => {
            Assert.That(test.Session.HeldCube, Is.Null);
            Assert.That(liftable.Count, Is.EqualTo(3));
            Assert.That(test.TakeSent(), Is.Empty);
        });
    }

    // Death takes what a character carries; a lift that was under way came after it.
    [Test]
    public void ADeadCharacter_LiftsNothing() {
        (TestGameSession test, FieldLiftable liftable) = Start(new Vector3(900, 0, 0));
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, true);
        Pickup(test);
        Assert.Multiple(() => {
            Assert.That(test.Session.HeldCube, Is.Null);
            Assert.That(liftable.Count, Is.EqualTo(3));
        });
    }

    // The last one taken from a map liftable (a live case: map 2000084, the object at 4500,2850,3300) only sets its
    // state to Removed (Liftable 2, state 1). A cube remove at its cell (30,19,22) made the client log "[ERROR] No
    // cube on that position = 30, 19, 22" in chat: the object is no cube the client holds.
    [Test]
    public void TheLastOfAMapLiftable_SendsNoCubeRemove() {
        (TestGameSession test, FieldLiftable liftable) = Start(new Vector3(4500, 2850, 3250), 1, new Vector3(4500, 2850, 3300));
        Pickup(test);
        Assert.Multiple(() => {
            Assert.That(test.Session.HeldCube, Is.Not.Null);
            Assert.That(liftable.State, Is.EqualTo(LiftableState.Removed));
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.Liftable, SendOp.SetCraftMode }));
        });
    }

    private static void SetTick(FieldManager field, long tick) {
        typeof(FieldManager).GetField("<FieldTick>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(field, tick);
    }

    // An object with two pieces (13 on 02000314: 2 pieces, 90 s). The time to come back runs from the first piece; the
    // last one taken after it starts it again. Such an object stayed empty for good.
    [TestCase(1000, 90000)] // taken in time: back 90 s after the first piece
    [TestCase(90000, 180000)]
    [TestCase(200000, 290000)]
    public void TheLastPieceTakenLate_TheObjectStillComesBack(long lastTaken, long back) {
        (TestGameSession test, FieldLiftable liftable) = Start(new Vector3(900, 0, 0), 2, regenTime: 90000);
        FieldManager field = test.Session.Field!;
        long start = field.FieldTick;
        Pickup(test);
        test.Session.HeldCube = null;

        SetTick(field, start + lastTaken);
        Pickup(test);
        Assert.That((liftable.State, liftable.Count), Is.EqualTo((LiftableState.Removed, 0)));
        liftable.Update(start + lastTaken);
        liftable.Update(start + back - 1);
        Assert.That(liftable.Count, Is.Zero);
        liftable.Update(start + back);

        Assert.That((liftable.State, liftable.Count), Is.EqualTo((LiftableState.Default, 2)));
    }

    // One update later than the whole time (a busy field) must not leave it empty.
    [Test]
    public void AnUpdateAfterTheTime_BringsTheObjectBack() {
        (TestGameSession test, FieldLiftable liftable) = Start(new Vector3(900, 0, 0), 1, regenTime: 1000);
        long start = test.Session.Field!.FieldTick;
        Pickup(test);

        liftable.Update(start + 1500);
        liftable.Update(start + 1550);

        Assert.That((liftable.State, liftable.Count), Is.EqualTo((LiftableState.Default, 1)));
    }

    // A plot cube on the map liftable's cell (a placed liftable) is another object: the last pickup leaves it.
    [Test]
    public void TheLastOfAMapLiftable_KeepsAPlotCubeOnItsCell() {
        (TestGameSession test, FieldLiftable liftable) = Start(new Vector3(4500, 2850, 3250), 1, new Vector3(4500, 2850, 3300));
        var plot = new Plot(new UgcMapGroup(0, 0, 0, new UgcMapGroup.Cost(0, 0, 0), new UgcMapGroup.Cost(0, 0, 0),
            new UgcMapGroup.Limits(0, 0, 0, 0, 0, 0)));
        var placed = new PlotCube(TestGameSession.Metadata(30000001)) { Position = new Vector3B(30, 19, 22), Type = PlotCube.CubeType.Liftable };
        plot.Cubes[placed.Position] = placed;
        test.Session.Field!.Plots[0] = plot;
        Pickup(test);
        Assert.Multiple(() => {
            Assert.That(liftable.State, Is.EqualTo(LiftableState.Removed));
            Assert.That(plot.Cubes, Does.ContainKey(new Vector3B(30, 19, 22)));
            Assert.That(test.TakeSentOps(), Is.EqualTo(new[] { SendOp.Liftable, SendOp.SetCraftMode }));
        });
    }

    [Test]
    public void Reach_IsTheLargestActionDistancePlusSlack() {
        Assert.Multiple(() => {
            Assert.That(InteractRules.InReach(Vector3.Zero, new Vector3(InteractRules.LiftReach + InteractRules.ReachSlack, 0, 0), InteractRules.LiftReach), Is.True);
            Assert.That(InteractRules.InReach(Vector3.Zero, new Vector3(InteractRules.LiftReach + InteractRules.ReachSlack + 1, 0, 0), InteractRules.LiftReach), Is.False);
        });
    }
}
