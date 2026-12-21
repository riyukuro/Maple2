using System;
using System.Collections.Generic;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game.Util;

namespace Maple2.Server.Tests.Game.PacketHandlers;

// MS2_MOVE_CHECKS=enforce through UserSyncHandler: a far sync is not passed on and the player is sent back where
// the window started (one MoveByPortal); a far sync again within MoveRules.PullBackEveryMs is refused as well,
// measured from the place sent back to, and is not answered with a second move.
public class UserSyncPullBackTests {
    private MoveCheckMode before;

    [SetUp]
    public void Enforce() {
        before = MoveCheckSetting.Mode;
        MoveCheckSetting.Mode = MoveCheckMode.Enforce;
    }

    [TearDown]
    public void Restore() => MoveCheckSetting.Mode = before;

    [Test]
    public void AFarSync_IsSentBackOnce_AndTheNextFarOneIsRefusedWithNoPacket() {
        TestGameSession test = SyncNumberTests.Start();
        SyncNumberTests.UserSync(test, 0, 100);
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(100).Within(0.01f), "a near sync moves");
        Assert.That(test.TakeSentOps(), Is.Empty);

        long start = Environment.TickCount64;
        SyncNumberTests.UserSync(test, 0, 5000);
        List<byte[]> sent = test.TakeSent();
        Assert.That(sent.ConvertAll(TestGameSession.Op), Is.EqualTo(new[] { SendOp.UserMoveByPortal, SendOp.SyncNumber }),
            "the far sync is answered with one move back and a new sync number");
        Assert.That(BitConverter.ToSingle(sent[0], 6), Is.EqualTo(100).Within(0.01f), "sent back where the window started");
        Assert.That(test.Session.Player.Position.X, Is.EqualTo(100).Within(0.01f), "the far sync does not move the player");

        // A client that does not follow the move: a far sync with the new number, from where it went.
        SyncNumberTests.UserSync(test, test.Session.SyncNumber, 9000);
        Assume.That(Environment.TickCount64 - start, Is.LessThan(MoveRules.PullBackEveryMs), "the second sync came within the pull-back time");
        Assert.That(test.TakeSentOps(), Is.Empty, "no second move within the pull-back time");
        Assert.That(test.Session.Player.Position.X, Is.Not.EqualTo(9000).Within(0.01f), "the second far sync is refused too");
        Assert.That(test.Session.Player.Moves.Fast, Is.EqualTo(2));
    }
}
