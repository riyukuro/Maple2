using System.Linq;
using System.Reflection;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Model;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// RequestMoveField 1 (leave) and 3 (return) come only from the fields the client offers a way out on (the system
// menu's map types, a dungeon, a home, the revival box: FieldLeaveRules). A move revives the player, so a dead one's
// planner, designer and model home moves are refused; the dungeon's leave stays the revival box's way out.
public class DeadMoveAndLeaveTests {
    private TestGameSession test = null!;

    private static MapMetadata MapOf(int id, MapType type) {
        MapMetadata map = TestGameSession.Map(id);
        return map with { Property = map.Property with { Type = type } };
    }

    private void Dead() {
        typeof(FieldPlayer).GetField("isDead", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(test.Session.Player, true);
    }

    private void Send(byte command) {
        test.TakeSent();
        new MoveFieldHandler().Handle(test.Session, TestGameSession.Packet(writer => writer.WriteByte(command)));
    }

    [TestCase((byte) 1, MapType.None)]
    [TestCase((byte) 3, MapType.None)]
    [TestCase((byte) 1, MapType.SurvivalSolo)]
    [TestCase((byte) 3, MapType.Shadow)]
    public void ALeaveFromAFieldThatOffersNone_IsRefusedWithNoAnswer(byte command, MapType type) {
        test = new TestGameSession();
        test.Start();
        test.EnterMap(MapOf(2000062, type));
        FieldManager field = test.Session.Field!;
        Send(command);
        Assert.Multiple(() => {
            Assert.That(test.TakeSent(), Is.Empty);
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(test.Session.Field, Is.SameAs(field));
        });
    }

    // The revival box's leave from a dungeon is served for a dead player.
    [Test]
    public void ADeadPlayersLeaveFromADungeon_IsServed() {
        test = new TestGameSession();
        test.Start();
        test.EnterMovingOut(TestGameSession.Map(2000001));
        // The leave goes to the return map, which the move to another server needs metadata of.
        test.AddEnterableMap(TestGameSession.Map(Constant.DefaultReturnMapId));
        Dead();
        Send(1);
        Assert.That(test.World.Moves, Has.Count.EqualTo(1));
    }

    [TestCase((byte) 4)]
    [TestCase((byte) 5)]
    [TestCase((byte) 6)]
    public void ADeadPlayersHomeMenuMove_IsRefused(byte command) {
        test = new TestGameSession();
        test.Start();
        test.Session.Housing.InitNewHome("home", null);
        Dead();
        Send(command);
        Assert.Multiple(() => {
            Assert.That(test.World.Moves, Is.Empty);
            Assert.That(test.TakeSent().Count(packet => packet.Length > 0), Is.Zero);
        });
    }
}
