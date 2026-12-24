using System;
using Grpc.Net.Client;
using Grpc.Net.ClientFactory;
using Maple2.Server.Core.Modules;
using Maple2.Server.Core.Network;
using Maple2.Server.Game.Util.Sync;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Maple2.Server.Tests.Core;

// A World server that was down is tried again every few seconds (GrpcReconnect), not after gRPC's growing wait.
public class GrpcReconnectTests {
    private static TimeSpan? MaxWait(GrpcClientModule module, string client) {
        var services = new ServiceCollection();
        module.Configure(services);
        using ServiceProvider provider = services.BuildServiceProvider();
        GrpcClientFactoryOptions options = provider.GetRequiredService<IOptionsMonitor<GrpcClientFactoryOptions>>().Get(client);
        Assert.That(options.Address, Is.Not.Null, client + " is no client of the module");
        var channel = new GrpcChannelOptions();
        foreach (Action<GrpcChannelOptions> configure in options.ChannelOptionsActions) {
            configure(channel);
        }
        return channel.MaxReconnectBackoff;
    }

    [TestCase("WorldClient")]
    [TestCase("GlobalClient")]
    public void TheWorldIsTriedAgainSoon(string client) {
        Assert.Multiple(() => {
            Assert.That(MaxWait(new WorldClientModule(), client), Is.EqualTo(GrpcReconnect.MaxWait));
            Assert.That(MaxWait(new GameWorldClientModule(), client), Is.EqualTo(GrpcReconnect.MaxWait));
        });
    }
}
