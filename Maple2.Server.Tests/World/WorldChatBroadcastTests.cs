using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Grpc.Core;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// WorldService.Chat for a world or super line goes to every channel: a channel that is down misses it and the
// others still get it, and the sender's channel gets no error back (its cost is kept).
public class WorldChatBroadcastTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private sealed class FakeChannel : ChannelClient {
        public readonly List<ChatRequest> Chats = [];
        public readonly List<DateTime?> Deadlines = [];
        public bool Down;

        public override ChatResponse Chat(ChatRequest request, CallOptions options) {
            Deadlines.Add(options.Deadline);
            if (Down) {
                throw new RpcException(new Status(StatusCode.Unavailable, "down"));
            }
            Chats.Add(request);
            return new ChatResponse();
        }
    }

    private static void AddChannel(ChannelClientLookup lookup, int id, ChannelClient client, bool instanced = false) {
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object channel = Activator.CreateInstance(channelType, Any, null,
            [Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active"), id, instanced, new IPEndPoint(IPAddress.Loopback, 0), client, null, (ushort) 0, 0], null)!;
        var channels = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        channels[id] = channel;
    }

    [TestCase(1, false)]
    [TestCase(2, false)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    public void Line_WithOneChannelDownReachesTheOthers(int down, bool super) {
        var lookup = new ChannelClientLookup();
        var channels = new Dictionary<int, FakeChannel>();
        for (int id = 1; id <= 3; id++) {
            channels[id] = new FakeChannel { Down = id == down };
            AddChannel(lookup, id, channels[id]);
        }
        var service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, lookup);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, new LoggerConfiguration().CreateLogger());

        var request = new ChatRequest { AccountId = 11, CharacterId = 11, Name = "sender", Message = "hello", Channel = 1 };
        if (super) {
            request.Super = new ChatRequest.Types.Super { ItemId = 20800100 };
        } else {
            request.World = new ChatRequest.Types.World();
        }
        Assert.DoesNotThrow(() => service.Chat(request, null!).GetAwaiter().GetResult());

        for (int id = 1; id <= 3; id++) {
            Assert.That(channels[id].Chats, Has.Count.EqualTo(id == down ? 0 : 1), $"channel {id}");
            // A channel that hangs is cut off by its own deadline, not waited on with the rest behind it.
            Assert.That(channels[id].Deadlines.Single(), Is.Not.Null.And.LessThanOrEqualTo(DateTime.UtcNow + WorldService.ChannelChatDeadline), $"channel {id}");
        }
    }

    // The home OX quiz promote line (UgcEvent) from a home on the instanced-content Game server: the World hands it
    // to the one channel it names, the host's, and no other.
    private static (WorldService Service, Dictionary<int, FakeChannel> Channels) PromoteWorld() {
        var lookup = new ChannelClientLookup();
        var channels = new Dictionary<int, FakeChannel>();
        foreach (int id in new[] { 0, 1, 3 }) {
            channels[id] = new FakeChannel();
            AddChannel(lookup, id, channels[id], instanced: id == 0);
        }
        var service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, lookup);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, new LoggerConfiguration().CreateLogger());
        return (service, channels);
    }

    private static ChatRequest Promote(int channel) => new() {
        AccountId = 11,
        CharacterId = 11,
        Name = "host",
        Message = "host's OX Quiz,0,0,2000,50,90",
        UgcEvent = new ChatRequest.Types.UgcEvent { TargetChannel = channel },
    };

    [Test]
    public void UgcEvent_GoesOnlyToTheNamedChannel() {
        (WorldService service, Dictionary<int, FakeChannel> channels) = PromoteWorld();

        service.Chat(Promote(3), null!).GetAwaiter().GetResult();

        Assert.Multiple(() => {
            Assert.That(channels[3].Chats, Has.Count.EqualTo(1));
            Assert.That(channels[3].Deadlines.Single(), Is.Not.Null.And.LessThanOrEqualTo(DateTime.UtcNow + WorldService.ChannelChatDeadline));
            Assert.That(channels[1].Chats, Is.Empty);
            Assert.That(channels[0].Chats, Is.Empty);
        });
    }

    // A channel the World does not have, 0 or below, or the instanced-content one: no channel gets the line and the
    // sender gets an answer, not an error.
    [TestCase(9)]
    [TestCase(0)]
    [TestCase(-1)]
    public void UgcEvent_NoChannelOfTheList_ReachesNoChannel(int target) {
        (WorldService service, Dictionary<int, FakeChannel> channels) = PromoteWorld();

        ChatResponse? response = null;
        Assert.DoesNotThrow(() => response = service.Chat(Promote(target), null!).GetAwaiter().GetResult());

        Assert.That(response, Is.Not.Null);
        foreach ((int id, FakeChannel channel) in channels) {
            Assert.That(channel.Deadlines, Is.Empty, $"channel {id}");
        }
    }
}
