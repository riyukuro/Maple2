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

    public const int MinLength = 16;

    private static string? Setting => Environment.GetEnvironmentVariable("GRPC_BIND_IP");

    private static string?[] Peers => [
        Environment.GetEnvironmentVariable("GRPC_WORLD_IP"), Environment.GetEnvironmentVariable("GRPC_LOGIN_IP"),
        Environment.GetEnvironmentVariable("GRPC_GAME_IP"),
    ];

    // Why this server must not start, or null: other machines could reach its internal port, and no secret guards it.
    public static string? Problem() => Problem(Target.GrpcBindAddress, Target.GrpcSecret, Setting, Peers);

    // address = where the port would listen, setting = GRPC_BIND_IP, peers = the GRPC_*_IP settings.
    public static string? Problem(IPAddress address, string secret, string? setting, params string?[] peers) {
        // The containers of one compose network, whose peers are service names, may start: nothing outside reaches their port.
        bool set = IPAddress.TryParse(setting?.Trim(), out _);
        if (IPAddress.IsLoopback(address) || !(set || peers.Any(OtherMachine)) || Weakness(secret) is not { } weakness) {
            return null;
        }
        // The secret itself is never written out.
        bool away = peers.Any(OtherMachine);
        string why = set ? "GRPC_BIND_IP is set" : "GRPC_WORLD_IP, GRPC_LOGIN_IP or GRPC_GAME_IP names another machine";
        string[] close = [
            .. set ? ["take GRPC_BIND_IP out of .env"] : Array.Empty<string>(),
            .. away ? ["set GRPC_WORLD_IP, GRPC_LOGIN_IP and GRPC_GAME_IP in .env to 127.0.0.1"] : Array.Empty<string>(),
        ];
        return $"""
            The server does not start: its internal gRPC port would be open to other machines (it listens on {address}, because {why}), and {weakness}. Whoever reaches that port controls the whole server.
              To keep it open: write GRPC_SECRET=<a random text> into .env, the same on every machine. "openssl rand -hex 32" makes one; any random text of {MinLength} characters or more will do.
              To close it, when World, Login and Game all run on this machine: {string.Join(" and ", close)}.
            """;
    }

    // What makes a secret none at all, or null. A text that is long enough may still be a copied sample: the command that
    // makes a secret, a comment behind the setting, a placeholder in brackets.
    private static string? Weakness(string secret) {
        if (secret.Length == 0) {
            return "GRPC_SECRET is not set";
        }
        if (secret.Length < MinLength) {
            return $"GRPC_SECRET is shorter than {MinLength} characters";
        }
        bool sample = secret[0] is '#' or '<' || secret.Contains("openssl rand", StringComparison.OrdinalIgnoreCase) || secret.Distinct().Count() < 4;
        return sample ? "GRPC_SECRET is a sample's text and not a secret" : null;
    }

    // A line at start for each setting that is not used, or that no other host can reach.
    public static void WarnOfSettings() {
        foreach (string warning in SettingWarnings(Target.GrpcBindAddress, Setting, Peers)) {
            Log.Warning("{Warning:l}", warning);
        }
    }

    public static IReadOnlyList<string> SettingWarnings(IPAddress address, string? setting, params string?[] peers) {
        var warnings = new List<string>();
        if (!IPAddress.TryParse(setting?.Trim(), out _) && !string.IsNullOrWhiteSpace(setting)) {
            warnings.Add($"GRPC_BIND_IP is not an IP address and is not used: the internal gRPC port listens on {address}");
        }
        if (IPAddress.IsLoopback(address) && peers.Any(Target.OtherHost)) {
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
