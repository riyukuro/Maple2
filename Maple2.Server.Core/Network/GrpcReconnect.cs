using System;
using Microsoft.Extensions.DependencyInjection;

namespace Maple2.Server.Core.Network;

public static class GrpcReconnect {
    // The longest wait between two tries to reach another server that refuses the connection (it is down). gRPC's own wait
    // grows with each try up to 2 minutes, and until the next try every call fails at once: after a World server was down
    // for a while the Game servers found it again only as much later, and refused every move until then.
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(5);

    public static IHttpClientBuilder AddGrpcReconnect(this IHttpClientBuilder client) {
        return client.ConfigureChannel(channel => channel.MaxReconnectBackoff = MaxWait);
    }
}
