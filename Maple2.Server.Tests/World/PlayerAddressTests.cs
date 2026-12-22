using System;
using System.Collections.Generic;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Service;
using Serilog;
using ChannelClient = Maple2.Server.Channel.Service.Channel.ChannelClient;

namespace Maple2.Server.Tests.World;

// WorldService.PlayerAddress (an address ban): every channel is asked, at once, and one that does not answer keeps
// the address found on another from nobody.
public class PlayerAddressTests {
    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private const long AccountId = 7;
    private const string Address = "203.0.113.9";

    private sealed class FakeChannel : ChannelClient {
        public string Address = "";
        public StatusCode? Error;
        // Thrown as it is: a client that is closed throws no RpcException.
        public Exception? Closed;
        // Held: the channel answers only when the test lets it.
        public readonly ManualResetEventSlim Answer = new(true);
        public readonly ManualResetEventSlim Asked = new();
        public long AccountAsked;

        public override PlayerAddressResponse PlayerAddress(PlayerAddressRequest request, CallOptions options) {
            AccountAsked = request.AccountId;
            Asked.Set();
            Answer.Wait(TimeSpan.FromSeconds(20));
            if (Closed != null) {
                throw Closed;
            }
            return Error is { } code
                ? throw new RpcException(new Status(code, "down"))
                : new PlayerAddressResponse { Address = Address };
        }
    }

    private FakeChannel[] channels = null!;
    private WorldService service = null!;

    [SetUp]
    public void SetUp() {
        var lookup = new ChannelClientLookup();
        channels = [new FakeChannel(), new FakeChannel(), new FakeChannel()];
        Type channelType = typeof(ChannelClientLookup).GetNestedType("Channel", BindingFlags.NonPublic)!;
        object active = Enum.Parse(typeof(ChannelClientLookup).GetNestedType("ChannelStatus", BindingFlags.NonPublic)!, "Active");
        var entries = (System.Collections.IDictionary) typeof(ChannelClientLookup).GetField("channels", Any)!.GetValue(lookup)!;
        for (int i = 0; i < channels.Length; i++) {
            entries[i + 1] = Activator.CreateInstance(channelType, Any, null,
                [active, i + 1, false, new IPEndPoint(IPAddress.Loopback, 0), channels[i], null, (ushort) 0, 0], null);
        }
        service = (WorldService) RuntimeHelpers.GetUninitializedObject(typeof(WorldService));
        typeof(WorldService).GetField("channelClients", Any)!.SetValue(service, lookup);
        typeof(WorldService).GetField("logger", Any)!.SetValue(service, new LoggerConfiguration().CreateLogger());
    }

    [TearDown]
    public void TearDown() {
        foreach (FakeChannel channel in channels) {
            channel.Answer.Set();
        }
    }

    private Task<PlayerAddressResponse> Ask() => service.PlayerAddress(new PlayerAddressRequest { AccountId = AccountId }, null!);

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void ThePlayerIsFoundOnAnyChannel(int on) {
        channels[on].Address = Address;

        Assert.Multiple(() => {
            Assert.That(Ask().Result.Address, Is.EqualTo(Address));
            Assert.That(channels[on].AccountAsked, Is.EqualTo(AccountId));
        });
    }

    [Test]
    public void AChannelThatDoesNotAnswer_HoldsUpNoFoundAddress() {
        channels[0].Answer.Reset();
        channels[1].Error = StatusCode.Unavailable;
        channels[2].Address = Address;

        Task<PlayerAddressResponse> asked = Ask();

        Assert.That(asked.Wait(TimeSpan.FromSeconds(5)), Is.True);
        Assert.That(asked.Result.Address, Is.EqualTo(Address));
    }

    // A channel whose client is closed while it is asked counts as one that did not answer.
    [TestCase(true)]
    [TestCase(false)]
    public void AChannelWhoseClientIsClosed_CountsAsUnanswered(bool found) {
        channels[0].Closed = new ObjectDisposedException("channel");
        channels[2].Answer.Reset();
        channels[2].Address = found ? Address : "";

        Task<PlayerAddressResponse> asked = Ask();
        channels[0].Asked.Wait(TimeSpan.FromSeconds(5));
        Thread.Sleep(100);
        channels[2].Answer.Set();

        PlayerAddressResponse? response = null;
        Assert.That(() => response = asked.GetAwaiter().GetResult(), Throws.Nothing);
        Assert.That(response!.Address, Is.EqualTo(found ? Address : ""));
        Assert.That(response.Unanswered, Is.EqualTo(found ? Array.Empty<int>() : new[] { 1 }));
    }

    [Test]
    public void AllAreAskedAtOnce() {
        foreach (FakeChannel channel in channels) {
            channel.Answer.Reset();
        }

        Task<PlayerAddressResponse> asked = Ask();

        Assert.Multiple(() => {
            foreach (FakeChannel channel in channels) {
                Assert.That(channel.Asked.Wait(TimeSpan.FromSeconds(5)), Is.True);
            }
            Assert.That(asked.IsCompleted, Is.False);
        });
    }

    [Test]
    public void NotFound_NamesTheChannelsThatDidNotAnswer() {
        Assert.Multiple(() => {
            PlayerAddressResponse none = Ask().Result;
            Assert.That(none.Address, Is.Empty);
            Assert.That(none.Unanswered, Is.Empty);
            channels[1].Error = StatusCode.DeadlineExceeded;
            PlayerAddressResponse unsure = Ask().Result;
            Assert.That(unsure.Address, Is.Empty);
            Assert.That(unsure.Unanswered, Is.EqualTo(new[] { 2 }));
        });
    }
}
