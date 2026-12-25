using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Model.Enum;
using Maple2.Model.Game;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// WorldService.Disconnect (a login of the account, a character select, a GM) of a player on the way to another
// channel: the session on the target channel can be loaded and play while the record still names the channel it
// left (its login writes the new channel after the load). Before, only the record's channel was asked, which has
// no session any more, so the session on the target channel played on next to the login that ended the account.
public class DisconnectChannelChangeTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long CharacterId = 11;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<long> Disconnects = [];
        public bool HasSession;
        public bool Held;
        public bool Unreachable;
        public readonly System.Threading.ManualResetEventSlim Asked = new();
        // A channel whose answer waits (its session's close) until the other channel was asked, or the wait ran out.
        public FakeChannel? WaitsFor;
        public bool SawTheOtherAsked;

        public override DisconnectResponse Disconnect(DisconnectRequest request, CallOptions options) {
            lock (Disconnects) {
                Disconnects.Add(request.CharacterId);
            }
            Asked.Set();
            if (WaitsFor != null) {
                SawTheOtherAsked = WaitsFor.Asked.Wait(2000);
            }
            if (Unreachable) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            return new DisconnectResponse { Success = HasSession, Held = HasSession && Held };
        }

        public override PlayerUpdateResponse UpdatePlayer(PlayerUpdateRequest request, CallOptions options) => new();

        public override AsyncUnaryCall<PlayerUpdateResponse> UpdatePlayerAsync(PlayerUpdateRequest request, CallOptions options) {
            return new AsyncUnaryCall<PlayerUpdateResponse>(
                System.Threading.Tasks.Task.FromResult(new PlayerUpdateResponse()),
                System.Threading.Tasks.Task.FromResult(new Grpc.Core.Metadata()),
                () => Status.DefaultSuccess,
                () => new Grpc.Core.Metadata(),
                () => { });
        }
    }

    private FakeChannel left = null!;
    private FakeChannel target = null!;
    private FakeChannel third = null!;
    private ConcurrentDictionary<long, PlayerInfo> players = null!;
    private WorldServer worldServer = null!;
    private WorldService service = null!;

    private static void AddChannel(ChannelClientLookup lookup, int id, ChannelClient client) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, false, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var channels = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        channels[id] = channel;
    }

    private static void Set(object target, string name, object value) {
        for (Type? type = target.GetType(); type != null; type = type.BaseType) {
            FieldInfo? field = type.GetField(name, Any | BindingFlags.DeclaredOnly);
            if (field != null) {
                field.SetValue(target, value);
                return;
            }
        }
        throw new MissingFieldException(target.GetType().Name, name);
    }

    [SetUp]
    public void SetUp() {
        var channels = new ChannelClientLookup();
        left = new FakeChannel();
        target = new FakeChannel();
        third = new FakeChannel();
        AddChannel(channels, 1, left);
        AddChannel(channels, 2, target);
        AddChannel(channels, 3, third);

        // The lookup's cache only: no database and no sync loop.
        var lookup = (PlayerInfoLookup) RuntimeHelpers.GetUninitializedObject(typeof(PlayerInfoLookup));
        players = new ConcurrentDictionary<long, PlayerInfo>();
        Set(lookup, "cache", players);
        Set(lookup, "channels", channels);
        Set(lookup, "logger", new LoggerConfiguration().CreateLogger());
        players[CharacterId] = new PlayerInfo(new CharacterInfo(CharacterId, CharacterId, "player", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) {
            Channel = 1,
        };

        worldServer = (WorldServer) RuntimeHelpers.GetUninitializedObject(typeof(WorldServer));
        GC.SuppressFinalize(worldServer);
        Set(worldServer, "<Migrations>k__BackingField", new Maple2.Server.Core.Helpers.MigrationTracker(WorldServer.MigrationLifetime));
        Set(worldServer, "playerInfoLookup", lookup);

        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        Set(service, "channelClients", channels);
        Set(service, "playerLookup", lookup);
        Set(service, "worldServer", worldServer);
        Set(service, "logger", new LoggerConfiguration().CreateLogger());
    }

    private DisconnectResponse Disconnect() {
        return service.Disconnect(new DisconnectRequest { CharacterId = CharacterId, Force = true }, null!).Result;
    }

    [Test]
    public void ASessionThatArrivedOnTheTarget_IsEnded() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        target.HasSession = true;

        Assert.Multiple(() => {
            Assert.That(Disconnect().Success, Is.True);
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The client was closed on the way: no session anywhere, and the token lives for up to 120 s more. The login that
    // asks for the end goes on at once and does not wait for the token (LoginEndsTokensTests: it ends it).
    [TestCase(1)]
    [TestCase(60)]
    [TestCase(110)]
    public void AClientClosedDuringItsMove_LogsInAtOnce(int secondsAgo) {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow.AddSeconds(-secondsAgo));

        DisconnectResponse answer = Disconnect();
        Assert.Multiple(() => {
            Assert.That(answer.Success, Is.True);
            Assert.That(answer.Held, Is.True);
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The session that left is still closing on the record's channel (after its move's save) while the client
    // already loads or plays on the target: both are ended. Before, the target was asked only when the record's
    // channel found no session, and the one on the target played on next to the login.
    [Test]
    public void ASessionStillClosingOnTheRecordsChannel_AlsoEndsTheOneOnTheTarget() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;
        target.HasSession = true;

        Assert.Multiple(() => {
            Assert.That(Disconnect().Success, Is.True);
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // Both channels are asked at once: each answers only after its session's close, and the login waits for the
    // longer of the two, not their sum. Before, the target was asked after the record's channel had answered.
    [Test]
    public void BothChannels_AreAskedAtOnce() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;
        target.HasSession = true;
        left.WaitsFor = target;
        target.WaitsFor = left;

        Assert.That(Disconnect().Success, Is.True);
        Assert.Multiple(() => {
            Assert.That(left.SawTheOtherAsked, Is.True);
            Assert.That(target.SawTheOtherAsked, Is.True);
        });
    }

    // The client has not reached the target yet: the target finds no session, and the kick still succeeds by the
    // record's channel.
    [Test]
    public void ASessionOnTheRecordsChannelOnly_Succeeds() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        left.HasSession = true;

        Assert.Multiple(() => {
            Assert.That(Disconnect().Success, Is.True);
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.EqualTo(new[] { CharacterId }));
        });
    }

    [Test]
    public void NoChannelChange_AsksTheRecordsChannelOnly() {
        left.HasSession = true;

        Disconnect();

        Assert.Multiple(() => {
            Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That(target.Disconnects, Is.Empty);
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The connection was lost on the way: the session that left is closed, and the client never used its token. Nobody
    // is playing, so the login that asks goes on. Before, it was told once that the account is in game.
    [TestCase(true)]
    [TestCase(false)]
    public void NoChannelHasASession_NobodyWasPlaying(bool moving) {
        if (moving) {
            worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        }

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held), Is.EqualTo((true, true)));
            Assert.That(new[] { left, target, third }, Has.All.Matches<FakeChannel>(channel => channel.Disconnects.Count == 1));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // The token was used, but no channel lists the session yet: somebody is about to play.
    [Test]
    public void AnArrivalNoChannelListsYet_IsNotNobody() {
        worldServer.Migrations.Begin(CharacterId, 1, 2, DateTime.UtcNow);
        worldServer.Migrations.Arrive(CharacterId, 2, DateTime.UtcNow);

        DisconnectResponse response = Disconnect();

        Assert.That((response.Success, response.Held), Is.EqualTo((true, false)));
    }

    // The note of the move is over (a load longer than its lifetime), and the session is on that channel: it is ended.
    // Before, only the record's channel was asked, and it played on next to the login.
    [TestCase(false)]
    [TestCase(true)]
    public void ASessionOnAChannelNobodyNamed_IsEnded(bool held) {
        third.HasSession = true;
        third.Held = held;

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That(third.Disconnects, Is.EqualTo(new[] { CharacterId }));
            Assert.That((response.Success, response.Held), Is.EqualTo((true, held)));
        });
    }

    [Test]
    public void AChannelThatDoesNotAnswer_IsNotNobody() {
        third.Unreachable = true;

        DisconnectResponse response = Disconnect();

        Assert.Multiple(() => {
            Assert.That((response.Success, response.Held), Is.EqualTo((true, false)));
            Assert.That(players[CharacterId].Channel, Is.EqualTo(-1));
        });
    }

    // A ban names the account: its online character is ended, whichever it is. Before, only the named character was
    // looked for, and a player on another character of the banned account played on.
    [TestCase(CharacterId)]
    [TestCase(12)]
    public void ByAccount_EndsTheCharacterThatIsOnline(long named) {
        players[12] = new PlayerInfo(new CharacterInfo(CharacterId, 12, "second", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) { Channel = -1 };
        left.HasSession = true;

        DisconnectResponse response = service.Disconnect(new DisconnectRequest {
            CharacterId = named, AccountId = CharacterId, Force = true,
        }, null!).Result;

        Assert.That(response.Success, Is.True);
        Assert.That(left.Disconnects, Is.EqualTo(new[] { CharacterId }));
    }

    // The account id of a player who is not online ends nobody else.
    [Test]
    public void ByAccount_NobodyOnline_EndsNobody() {
        players[12] = new PlayerInfo(new CharacterInfo(99, 12, "second", "", "", Gender.Male, Job.Newbie, 1), "", new AchievementInfo(), []) { Channel = -1 };
        left.HasSession = true;

        var error = Assert.Throws<RpcException>(() => service.Disconnect(new DisconnectRequest { CharacterId = 12, AccountId = 99, Force = true }, null!));

        Assert.That(error!.StatusCode, Is.EqualTo(StatusCode.NotFound));
        Assert.That(left.Disconnects, Is.Empty);
    }
}
