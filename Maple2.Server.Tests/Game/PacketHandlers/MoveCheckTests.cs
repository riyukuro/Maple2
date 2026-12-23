using System.Linq;
using System.Numerics;
using Maple2.Model.Enum;
using Maple2.Model.Metadata;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.PacketHandlers;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// The position checks as a session runs them (MoveCheck): what is refused by default, on foot and on a mount, and that a
// refused player is put back with one move.
public class MoveCheckTests {
    private static readonly RideMetadataSpeed Speed = new(5.25f, 8f, 10f, 3.5f);

    private static int Moves(TestGameSession test) => test.TakeSent().Count(packet => TestGameSession.Op(packet) == SendOp.UserMoveByPortal);

    [Test]
    public void AMountBeyondItsSpeed_IsPutBack() {
        TestGameSession test = RideSpeedTests.Start(Speed);
        RideSpeedTests.Sync(test, 0, 1000);
        RideSpeedTests.Sync(test, 2600, 1500);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(2600).Within(0.1f), "a fast ride's own way");
        Assert.That(Moves(test), Is.Zero);

        RideSpeedTests.Sync(test, 9000, 1600);
        Assert.That(test.Session.Player.Position.X, Is.LessThan(2700), "not passed on");
        Assert.That(Moves(test), Is.EqualTo(1));
    }

    [Test]
    public void APlayerOnFootBeyondTheBound_IsPutBack() {
        TestGameSession test = SyncNumberTests.Start();
        SyncNumberTests.UserSync(test, 0, 100);
        test.TakeSent();
        SyncNumberTests.UserSync(test, 0, 5000);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(100).Within(0.1f));
        Assert.That(Moves(test), Is.EqualTo(1));
    }
}
