using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Maple2.Model.Enum;
using Maple2.Server.Core.Constants;
using Maple2.Server.Game;
using Maple2.Server.Game.Packets;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.World.Service;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Maple2.Server.Tests.Game;

// The home OX quiz promote line (chat kind 22) of a host whose home is on the instanced-content Game server: the
// World hands it to the host's channel, which sends it to every session it holds.
public class UgcEventChatBroadcastTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static (TestGameSession[] Tests, GameServer Server) Channel(int count) {
        DbContextOptions options = new DbContextOptionsBuilder()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        TestGameSession[] tests = Enumerable.Range(0, count).Select(_ => new TestGameSession(options)).ToArray();
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        var sessions = new ConcurrentDictionary<long, GameSession>();
        foreach (TestGameSession test in tests) {
            test.AddMap(TestGameSession.Map(2000023));
            GameSession session = test.Start();
            test.EnterMap(TestGameSession.Map(2000023));
            test.TakeSent();
            sessions[session.CharacterId] = session;
        }
        Assume.That(sessions, Has.Count.EqualTo(tests.Length));
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
        return (tests, server);
    }

    private static string[] Lines(TestGameSession test) =>
        test.TakeSent().Where(packet => TestGameSession.Op(packet) == SendOp.UserChat).Select(Convert.ToHexString).ToArray();

    [Test]
    public void PromoteLine_GoesToEverySessionOfTheChannel() {
        (TestGameSession[] tests, GameServer server) = Channel(3);
        var channel = new ChannelService(server, null!, tests[0].Storage, null!, null!, null!);

        channel.Chat(new ChatRequest {
            AccountId = 1,
            CharacterId = 2,
            Name = "host",
            Message = "host's OX Quiz,0,0,2000,50,90",
            UgcEvent = new ChatRequest.Types.UgcEvent { TargetChannel = 3 },
        }, null!).GetAwaiter().GetResult();

        string expected = Convert.ToHexString(ChatPacket.Message(1, 2, "host", ChatType.UgcEvent, "host's OX Quiz,0,0,2000,50,90").ToArray());
        foreach (TestGameSession test in tests) {
            Assert.That(Lines(test), Is.EqualTo(new[] { expected }));
        }
    }

    // On the instanced Game server the line also goes to the host's channel players standing there, not to the others.
    [Test]
    public void ReturnChannelBroadcast_ReachesOnlyThatChannelsPlayers() {
        (TestGameSession[] tests, GameServer server) = Channel(2);
        tests[0].Session.Player.Value.Character.ReturnChannel = 3;
        tests[1].Session.Player.Value.Character.ReturnChannel = 4;

        server.BroadcastReturnChannel(3, ChatPacket.Message(1, 2, "host", ChatType.UgcEvent, "line"));

        Assert.Multiple(() => {
            Assert.That(Lines(tests[0]), Has.Length.EqualTo(1));
            Assert.That(Lines(tests[1]), Is.Empty);
        });
    }
}
