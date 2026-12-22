using Grpc.Core;
using Maple2.Server.Game.Manager;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Manager;

// The World server moves a member to another party inside its own call to this channel: a party that cannot be read
// leaves this member without one, and the call goes on for the other members.
public class PartyLoadMovedTests {
    [Test]
    public void LoadMoved_NoAnswerFromTheWorld_DoesNotFailTheCall() {
        var test = new TestGameSession();
        GameSession session = test.Start();
        session.Party = new PartyManager(test.World, session);
        test.World.PartyInfoWorld = _ => throw new RpcException(new Status(StatusCode.Unavailable, "down"));

        Assert.DoesNotThrow(() => session.Party.LoadMoved(5));

        Assert.That(session.Party.Party, Is.Null);
    }
}
