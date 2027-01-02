using System.Net;
using System.Security.Cryptography;
using System.Text;
using Grpc.AspNetCore.Server;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.ClientFactory;
using Maple2.Server.Core.Constants;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace Maple2.Server.Core.Network;

// The shared secret of the internal gRPC calls (GRPC_SECRET). A client with one sends it (hashed, so that any text fits
// a header) with every call; a server with one refuses every call without it, whatever the service. The calls are not
// encrypted: over a network others can listen on, they need a tunnel of their own.
public sealed class GrpcSecret : Interceptor {
    public const string Header = "x-server-secret";

    private readonly string value;

    public GrpcSecret(string secret) {
        value = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
    }

    // For AddGrpc: every service of the server checks the secret, when there is one.
    public static void Check(GrpcServiceOptions options) => Check(options, Target.GrpcSecret);

    public static void Check(GrpcServiceOptions options, string secret) {
        if (secret.Length > 0) {
            options.Interceptors.Add<GrpcSecret>(secret);
        }
    }

    // A line at start for each setting that leaves the internal calls open, or that no other host can reach.
    public static void WarnOfSettings() {
        foreach (string warning in SettingWarnings(Target.GrpcBindAddress, Target.GrpcSecret, Environment.GetEnvironmentVariable("GRPC_BIND_IP"),
                     Environment.GetEnvironmentVariable("GRPC_WORLD_IP"), Environment.GetEnvironmentVariable("GRPC_LOGIN_IP"),
                     Environment.GetEnvironmentVariable("GRPC_GAME_IP"))) {
            Log.Warning("{Warning:l}", warning);
        }
    }

    // address = where the port listens, setting = GRPC_BIND_IP, peers = the GRPC_*_IP settings.
    public static IReadOnlyList<string> SettingWarnings(IPAddress address, string secret, string? setting, params string?[] peers) {
        var warnings = new List<string>();
        bool loopback = IPAddress.IsLoopback(address);
        bool set = IPAddress.TryParse(setting?.Trim(), out _);
        if (!set && !string.IsNullOrWhiteSpace(setting)) {
            warnings.Add($"GRPC_BIND_IP is not an IP address and is not used: the internal gRPC port listens on {address}");
        }
        // The containers of one compose network, whose peers are service names, are not warned: nothing outside reaches their port.
        if (!loopback && secret.Length == 0 && (set || peers.Any(OtherMachine))) {
            warnings.Add($"The internal gRPC port listens on {address} without a GRPC_SECRET: whoever reaches it controls the server");
        }
        if (loopback && peers.Any(Target.OtherHost)) {
            warnings.Add($"The internal gRPC port listens on {address} only; servers on other hosts need GRPC_BIND_IP and GRPC_SECRET here");
        }
        return warnings;
    }

    // True for a peer named by an address or a full host name. A bare name is a service of the same compose network.
    private static bool OtherMachine(string? peer) {
        return Target.OtherHost(peer) && (IPAddress.TryParse(peer!.Trim(), out _) || peer.Contains('.'));
    }

    private void Require(ServerCallContext context) {
        string sent = context.RequestHeaders.GetValue(Header) ?? string.Empty;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(value))) {
            throw new RpcException(new Status(StatusCode.Unauthenticated, "GRPC_SECRET differs"));
        }
    }

    public override Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest request, ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation) {
        Require(context);
        return continuation(request, context);
    }

    public override Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context, ClientStreamingServerMethod<TRequest, TResponse> continuation) {
        Require(context);
        return continuation(requestStream, context);
    }

    public override Task ServerStreamingServerHandler<TRequest, TResponse>(TRequest request, IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context, ServerStreamingServerMethod<TRequest, TResponse> continuation) {
        Require(context);
        return continuation(request, responseStream, context);
    }

    public override Task DuplexStreamingServerHandler<TRequest, TResponse>(IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream, ServerCallContext context, DuplexStreamingServerMethod<TRequest, TResponse> continuation) {
        Require(context);
        return continuation(requestStream, responseStream, context);
    }

    // A client call's headers with the secret; the caller's own headers stay as they are.
    internal Metadata Sent(Metadata? headers) {
        var sent = new Metadata();
        foreach (Metadata.Entry entry in headers ?? Metadata.Empty) {
            sent.Add(entry);
        }
        sent.Add(Header, value);
        return sent;
    }
}

public static class GrpcSecretExtensions {
    // The calls of this client carry the secret, when there is one.
    public static CallInvoker WithGrpcSecret(this ChannelBase channel) => channel.WithGrpcSecret(Target.GrpcSecret);

    public static CallInvoker WithGrpcSecret(this ChannelBase channel, string secret) {
        CallInvoker invoker = channel.CreateCallInvoker();
        return secret.Length == 0 ? invoker : invoker.Intercept(new GrpcSecret(secret).Sent);
    }

    public static IHttpClientBuilder AddGrpcSecret(this IHttpClientBuilder client) => client.AddGrpcSecret(Target.GrpcSecret);

    public static IHttpClientBuilder AddGrpcSecret(this IHttpClientBuilder client, string secret) {
        if (secret.Length > 0) {
            var sender = new GrpcSecret(secret);
            client.Services.Configure<GrpcClientFactoryOptions>(client.Name, options => options.CallOptionsActions.Add(call =>
                call.CallOptions = call.CallOptions.WithHeaders(sender.Sent(call.CallOptions.Headers))));
        }
        return client;
    }
}
