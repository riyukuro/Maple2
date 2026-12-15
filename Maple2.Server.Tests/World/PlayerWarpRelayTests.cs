using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using Grpc.Core;
using Maple2.Model.Game;
using Maple2.Server.Tests.Game;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using NUnit.Framework;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// The World passes a recall or home invite, and its answer, to the server its receiver is on: a channel or the
// server that runs homes (channel 0). A receiver that is offline, or a server that does not answer, gives the
// request's "not found" error: -1 for home invites, 6 for recalls.
public class PlayerWarpRelayTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long ReceiverId = 4242;

    private sealed class FakeChannelClient(bool fail) : ChannelClient {
        public readonly List<PlayerWarpRequest> Requests = [];

        public override PlayerWarpResponse PlayerWarp(PlayerWarpRequest request, CallOptions options) {
            Requests.Add(request);
            if (fail) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            return new PlayerWarpResponse();
        }
    }

    private sealed class World : IDisposable {
        public readonly WorldService Service;
        private readonly ChannelClientLookup channels = new();
        private readonly PlayerInfoLookup lookup;
        private readonly ConcurrentDictionary<long, PlayerInfo> cache;
        private readonly PlayerInfo template;

        public World() {
            var test = new TestGameSession();
            test.Start();
            lookup = new PlayerInfoLookup(test.Storage, channels);
            Service = new WorldService(null!, null!, channels, lookup, null!, null!, null!, null!, null!, null!, null!, null!, null!,
                null!, null!, null!, null!, null!);
            cache = (ConcurrentDictionary<long, PlayerInfo>) typeof(PlayerInfoLookup).GetField("cache", Any)!.GetValue(lookup)!;
            template = (PlayerInfo) test.Session.Player.Value;
        }

        public void AddChannel(int id, ChannelClient client) {
            Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
            object status = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
            object entry = Activator.CreateInstance(channelType, Any, null,
                [status, id, id == 0, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
            var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(channels)!;
            entries[id] = entry;
        }

        // channel -1 is offline.
        public void Receiver(int channel) {
            PlayerInfo info = template.Clone();
            info.Channel = (short) channel;
            cache[ReceiverId] = info;
        }

        public PlayerWarpResponse Warp(PlayerWarpRequest request) => Service.PlayerWarp(request, null!).GetAwaiter().GetResult();

        public void Dispose() => lookup.Dispose();
    }

    private static readonly (string Name, Func<PlayerWarpRequest> Request, int NotFound)[] Requests = [
        ("HomeInvite", () => new PlayerWarpRequest {
            RequesterId = 1,
            HomeInvite = new PlayerWarpRequest.Types.HomeInvite { TargetId = ReceiverId, InviterAccountId = 2, InviterName = "Inviter" },
        }, -1),
        ("HomeInviteResult", () => new PlayerWarpRequest {
            RequesterId = 1,
            HomeInviteResult = new PlayerWarpRequest.Types.HomeInviteResult { InviterId = ReceiverId, InviteeName = "Invitee", Result = 1 },
        }, -1),
        ("RecallInvite", () => new PlayerWarpRequest {
            RequesterId = 1,
            RecallInvite = new PlayerWarpRequest.Types.RecallInvite { TargetId = ReceiverId, CallerName = "Caller", MapId = 2000001 },
        }, 6),
        ("RecallResult", () => new PlayerWarpRequest {
            RequesterId = 1,
            RecallResult = new PlayerWarpRequest.Types.RecallResult { CallerId = ReceiverId, TargetName = "Target", Recalled = true },
        }, 6),
    ];

    private static IEnumerable<TestCaseData> Cases() {
        foreach ((string name, Func<PlayerWarpRequest> request, int notFound) in Requests) {
            yield return new TestCaseData(request, notFound).SetArgDisplayNames(name);
        }
    }

    [TestCaseSource(nameof(Cases))]
    public void Request_ReachesTheServerTheReceiverIsOn(Func<PlayerWarpRequest> request, int notFound) {
        foreach (int channel in new[] { 0, 2 }) {
            using var world = new World();
            var home = new FakeChannelClient(fail: false);
            var other = new FakeChannelClient(fail: false);
            world.AddChannel(0, home);
            world.AddChannel(2, other);
            world.Receiver(channel);

            PlayerWarpRequest sent = request();
            PlayerWarpResponse response = world.Warp(sent);

            Assert.That(response.Error, Is.Zero, $"channel {channel}");
            FakeChannelClient target = channel == 0 ? home : other;
            FakeChannelClient notTarget = channel == 0 ? other : home;
            Assert.That(target.Requests, Is.EqualTo(new[] { sent }), $"channel {channel}");
            Assert.That(notTarget.Requests, Is.Empty, $"channel {channel}");
        }
    }

    [TestCaseSource(nameof(Cases))]
    public void Request_ForAnOfflineReceiver_IsNotFoundAndGoesNowhere(Func<PlayerWarpRequest> request, int notFound) {
        using var world = new World();
        var home = new FakeChannelClient(fail: false);
        var other = new FakeChannelClient(fail: false);
        world.AddChannel(0, home);
        world.AddChannel(2, other);
        world.Receiver(-1);

        PlayerWarpResponse response = world.Warp(request());

        Assert.That(response.Error, Is.EqualTo(notFound));
        Assert.That(home.Requests, Is.Empty);
        Assert.That(other.Requests, Is.Empty);
    }

    [TestCaseSource(nameof(Cases))]
    public void Request_ToAServerThatDoesNotAnswer_IsNotFound(Func<PlayerWarpRequest> request, int notFound) {
        foreach (int channel in new[] { 0, 2 }) {
            using var world = new World();
            var down = new FakeChannelClient(fail: true);
            world.AddChannel(channel, down);
            world.Receiver(channel);

            PlayerWarpResponse response = world.Warp(request());

            Assert.That(response.Error, Is.EqualTo(notFound), $"channel {channel}");
            Assert.That(down.Requests, Has.Count.EqualTo(1), $"channel {channel}");
        }
    }
}
