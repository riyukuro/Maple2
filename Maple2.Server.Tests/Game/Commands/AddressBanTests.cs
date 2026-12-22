using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.CommandLine;
using System.CommandLine.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Grpc.Core;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;

namespace Maple2.Server.Tests.Game.Commands;

// An address ban of a player on another channel: the address comes from that channel through the World.
public class AddressBanTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const string Address = "203.0.113.9";

    private TestGameSession test = null!;
#pragma warning disable NUnit1032 // made without its constructor: nothing to dispose
    private GameSession session = null!;
#pragma warning restore NUnit1032
    private long accountId;
    private readonly List<string> told = [];

    [SetUp]
    public void SetUp() {
        test = new TestGameSession();
        session = test.Start();
        test.EnterMap(TestGameSession.Map(2000001));
        SetSessions(typeof(GameSession).GetField("server", Any)!.GetValue(session)!);
        using GameStorage.Request db = test.Storage.Context();
        Account account = db.CreateAccount(new Account { Username = "target", MachineId = Guid.NewGuid() }, "password")!;
        accountId = account.Id;
        var target = new Character { AccountId = accountId, Name = "Target", Mastery = new Mastery(), MapId = 2000001 };
        target.ReturnMaps.Push(target.MapId);
        db.CreateCharacter(target);
        told.Clear();
        test.TakeSent();
    }

    private static void SetSessions(object server, params GameSession[] on) {
        var sessions = new ConcurrentDictionary<long, GameSession>(on.ToDictionary(entry => entry.CharacterId));
        typeof(GameServer).GetField("sessions", Any)!.SetValue(server, sessions);
    }

    private static void SetAddress(GameSession of, string name) =>
        typeof(Maple2.Server.Core.Network.Session).GetField("name", Any)!.SetValue(of, name);

    private void Ban() => new BanCommand(session).Invoke(["Target", "-t", "ip", "reason"], new TestConsole());

    private string[] BannedAddresses() {
        using var context = new Ms2Context(test.Options);
        return context.Ban.Where(ban => ban.AccountId == accountId).Select(ban => ban.IpAddress!).ToArray();
    }

    // What the GM was told in packets since the command answered.
    private string Told() {
        lock (told) {
            told.AddRange(test.TakeSent().Select(packet => Encoding.Unicode.GetString(packet) + Encoding.Unicode.GetString(packet[1..])));
            return string.Join('\n', told);
        }
    }

    [Test]
    public void OnAnotherChannel_IsBannedByItsAddressAndKicked() {
        test.World.OnPlayerAddress = request => new PlayerAddressResponse { Address = request.AccountId == accountId ? Address : "" };

        Ban();

        Assert.That(BannedAddresses, Is.EqualTo(new[] { Address }).After(5000, 20));
        Assert.That(() => test.World.Disconnects.ToArray().Select(request => request.AccountId), Is.EqualTo(new[] { accountId }).After(5000, 20));
        Assert.That(Told, Does.Contain("IP banned").After(5000, 20));
    }

    [Test]
    public void TheCommandDoesNotWaitForTheChannels() {
        using var answer = new ManualResetEventSlim();
        test.World.OnPlayerAddress = _ => {
            answer.Wait(TimeSpan.FromSeconds(20));
            return new PlayerAddressResponse { Address = Address };
        };

        Ban();

        Assert.That(BannedAddresses(), Is.Empty);
        answer.Set();
        Assert.That(BannedAddresses, Is.EqualTo(new[] { Address }).After(5000, 20));
    }

    // Each failure tells the GM what is known: offline, not sure, or nobody could be asked.
    [TestCase("none", "must be online")]
    [TestCase("unanswered", "channel 2, 3 did not answer")]
    [TestCase("world", "the World server did not answer")]
    public void NoAddress_BansNothingAndSaysWhy(string how, string message) {
        test.World.OnPlayerAddress = _ => how switch {
            "world" => throw new RpcException(new Status(StatusCode.Unavailable, "down")),
            "unanswered" => new PlayerAddressResponse { Unanswered = { 3, 2 } },
            _ => new PlayerAddressResponse(),
        };

        Ban();

        Assert.That(Told, Does.Contain(message).After(5000, 20));
        Assert.Multiple(() => {
            Assert.That(BannedAddresses(), Is.Empty);
            Assert.That(test.World.Disconnects, Is.Empty);
        });
    }

    [Test]
    public void AChannelAnswersTheAddressOfItsOwnPlayer() {
        var server = (GameServer) RuntimeHelpers.GetUninitializedObject(typeof(GameServer));
        SetSessions(server, session);
        SetAddress(session, $"{Address}:50123");
        var channel = new ChannelService(server, null!, test.Storage, null!, null!, null!);

        string Ask(long account) => channel.PlayerAddress(new PlayerAddressRequest { AccountId = account }, null!).Result.Address;

        Assert.Multiple(() => {
            Assert.That(Ask(session.AccountId), Is.EqualTo(Address));
            Assert.That(Ask(session.AccountId + 1000), Is.Empty);
        });
    }
}
