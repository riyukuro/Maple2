using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Grpc.Core;
using Maple2.Server.Core.Modules;
using Maple2.Server.Game.Service;
using Maple2.Server.Global.Service;
using Maple2.Server.World.Service;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using GlobalClient = Maple2.Server.Global.Service.Global.GlobalClient;
using ServiceDescriptor = Google.Protobuf.Reflection.ServiceDescriptor;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

namespace Maple2.Server.Tests.Core;

// A server's calls to another server end by a deadline when they set none (DefaultDeadline).
public class DefaultDeadlineTests {
    // Answers nothing useful and keeps the deadline each call was sent with (the grpc-timeout header).
    private sealed class Recorder : HttpMessageHandler {
        public readonly ConcurrentDictionary<string, bool> HasDeadline = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
            HasDeadline[request.RequestUri!.Segments[^1]] = request.Headers.Contains("grpc-timeout");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request, Version = HttpVersion.Version20 });
        }
    }

    // The Login server's clients (Program.cs): every way it asks the World, the web login's Global service included.
    [Test]
    public void TheLoginServersWorldCalls_HaveADeadline() {
        var recorder = new Recorder();
        var services = new ServiceCollection();
        new WorldClientModule().Configure(services);
        services.ConfigureAll<HttpClientFactoryOptions>(options => options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = recorder));
        using ServiceProvider provider = services.BuildServiceProvider();
        var world = provider.GetRequiredService<WorldClient>();
        var global = provider.GetRequiredService<GlobalClient>();

        Assert.Throws<RpcException>(() => world.AcquireLock(new LockRequest()));
        Assert.Throws<RpcException>(() => world.Disconnect(new DisconnectRequest()));
        Assert.ThrowsAsync<RpcException>(async () => await world.AccountInfoAsync(new PlayerInfoRequest()));
        Assert.Throws<RpcException>(() => global.Login(new LoginRequest()));

        Assert.That(recorder.HasDeadline.OrderBy(entry => entry.Key), Is.EqualTo(new Dictionary<string, bool> {
            ["AccountInfo"] = true,
            ["AcquireLock"] = true,
            ["Disconnect"] = true,
            ["Login"] = true,
        }));
    }

    // A kick is answered once the kicked session's last save ended. Whoever asks waits longer than whoever is asked,
    // so the answer is the channel's and not a deadline: a login let in before that save would read old data.
    [Test]
    public void AKick_IsWaitedForLongerThanTheChannelWaits() {
        Assert.Multiple(() => {
            Assert.That(DefaultDeadline.Channel.WaitFor("Disconnect"), Is.GreaterThan(ChannelService.CloseWait));
            Assert.That(DefaultDeadline.World.WaitFor("Disconnect"), Is.GreaterThan(DefaultDeadline.Channel.WaitFor("Disconnect")));
        });
    }

    // The calls with their own value are found by name: each name is a call of its service.
    [Test]
    public void TheNamedCallsExist() {
        static IEnumerable<string> Unknown(DefaultDeadline deadline, ServiceDescriptor service) =>
            deadline.Own.Keys.Where(name => service.FindMethodByName(name) == null);

        Assert.Multiple(() => {
            Assert.That(Unknown(DefaultDeadline.World, Maple2.Server.World.Service.World.Descriptor), Is.Empty);
            Assert.That(Unknown(DefaultDeadline.Channel, Maple2.Server.Channel.Service.Channel.Descriptor), Is.Empty);
            Assert.That(DefaultDeadline.Login.Own, Is.Empty);
        });
    }
}
