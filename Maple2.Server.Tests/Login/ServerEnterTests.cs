using System;
using System.Collections.Generic;
using System.Linq;
using Grpc.Core;
using Maple2.Server.Core.Constants;
using Maple2.Server.Login.PacketHandlers;
using Maple2.Server.Login.Session;
using Maple2.Server.Tests.Game;

namespace Maple2.Server.Tests.Login;

// The return to the character list: ResponseKey is answered with MoveResult only; the client then sends
// ServerEnter, which lists the banners, the servers and the characters once.
public class ServerEnterTests {
    [Test]
    public void TheListsAreSentOnceOnServerEnter() {
        var test = new TestLoginSession();
        LoginSession session = test.Start(init: false);
        var machineId = Guid.NewGuid();

        new ResponseKeyHandler { World = test.World }.Handle(session, TestGameSession.Packet(writer => {
            writer.WriteLong(test.AccountId);
            writer.WriteLong(77);
            writer.WriteBytes(machineId.ToByteArray());
        }));

        List<byte[]> sent = test.TakeSent();
        Assert.Multiple(() => {
            Assert.That(Convert.ToHexString(sent.Single()), Is.EqualTo("0D00" + "00"));
            Assert.That(test.World.Arrivals.Select(arrival => (arrival.AccountId, arrival.Token, arrival.MachineId)),
                Is.EqualTo(new[] { (test.AccountId, 77UL, machineId.ToString()) }));
            Assert.That(session.AccountId, Is.EqualTo(test.AccountId));
        });

        new ServerEnterHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteInt(1)));

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] {
            SendOp.BannerList, SendOp.ServerList,
            SendOp.CharMaxCount, SendOp.CharacterList, SendOp.CharacterList, SendOp.CharacterList,
            SendOp.GameEvent,
        }));
        Assert.That(test.Errors, Is.Empty);
    }

    // A World server that does not answer: the server list has no channels, the characters are still listed. Before,
    // the player back from the game lost the connection.
    [Test]
    public void AWorldThatDoesNotAnswer_LeavesTheCharacterList() {
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        test.World.ChannelsError = new RpcException(new Status(StatusCode.DeadlineExceeded, "no answer"));
        test.TakeSent();

        Assert.DoesNotThrow(() => new ServerEnterHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteInt(1))));

        Assert.That(test.TakeSentOps(), Is.EqualTo(new[] {
            SendOp.BannerList, SendOp.ServerList,
            SendOp.CharMaxCount, SendOp.CharacterList, SendOp.CharacterList, SendOp.CharacterList,
            SendOp.GameEvent,
        }));
    }

    // The client sends ServerEnter only on the MoveResult that follows the entry (ResponseKey): one before it lists
    // nothing (there is no account yet).
    [Test]
    public void ServerEnterBeforeTheLogin_ListsNothing() {
        var test = new TestLoginSession();
        LoginSession session = test.Start(init: false);
        session.State = Maple2.Model.Enum.SessionState.ChangeMap;

        Assert.DoesNotThrow(() => new ServerEnterHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteInt(1))));

        Assert.That(test.TakeSent(), Is.Empty);
        Assert.That(test.Errors, Is.Empty);
    }

    // From the server list the client logs in anew before it lists characters: a ServerEnter there is refused as
    // the session's other account packets are.
    [Test]
    public void ServerEnterAfterLeavingTheCharacterList_ListsNothing() {
        var test = new TestLoginSession();
        LoginSession session = test.Start();
        typeof(LoginSession).GetProperty(nameof(LoginSession.LeftCharacterList))!.SetValue(session, true);
        test.TakeSent();

        new ServerEnterHandler().Handle(session, TestGameSession.Packet(writer => writer.WriteInt(1)));

        Assert.That(test.TakeSentOps(), Does.Not.Contain(SendOp.CharacterList));
    }
}
