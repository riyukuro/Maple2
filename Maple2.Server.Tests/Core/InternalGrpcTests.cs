using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Grpc.Core;
using Grpc.Health.V1;
using Grpc.Net.Client;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Network;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Maple2.Server.Tests.Core;

public class InternalGrpcTests {
    // Opening the client ports does not open the internal ones.
    [TestCase(null, false, "0.0.0.0", "127.0.0.1", ExpectedResult = "127.0.0.1")]
    [TestCase(null, false, "192.0.2.5", "192.0.2.6", ExpectedResult = "127.0.0.1")]
    [TestCase("", false, "0.0.0.0", null, ExpectedResult = "127.0.0.1")]
    [TestCase("nonsense", false, "0.0.0.0", null, ExpectedResult = "127.0.0.1")]
    // A loopback address of its own is followed.
    [TestCase(null, false, "127.0.0.9", null, ExpectedResult = "127.0.0.9")]
    // The setting.
    [TestCase("192.0.2.5", false, "0.0.0.0", "192.0.2.6", ExpectedResult = "192.0.2.5")]
    [TestCase("127.0.0.1", true, "0.0.0.0", "world", ExpectedResult = "127.0.0.1")]
    // compose.yml: the peers are other containers. Host networking: they are loopback.
    [TestCase(null, true, "0.0.0.0", "world", ExpectedResult = "0.0.0.0")]
    [TestCase(null, true, "0.0.0.0", "127.0.0.1", ExpectedResult = "127.0.0.1")]
    [TestCase(null, true, "0.0.0.0", "localhost", ExpectedResult = "127.0.0.1")]
    [TestCase(null, true, "0.0.0.0", " 127.0.0.1 ", ExpectedResult = "127.0.0.1")]
    [TestCase(" 192.0.2.5 ", false, "0.0.0.0", null, ExpectedResult = "192.0.2.5")]
    [TestCase(null, true, "0.0.0.0", null, ExpectedResult = "127.0.0.1")]
    public string BindAddress(string? setting, bool container, string bind, string? peer) {
        return Target.ParseGrpcBindAddress(setting, container, IPAddress.Parse(bind), null, peer, "127.0.0.1").ToString();
    }

    private const string Long = "0123456789abcdef"; // the shortest that is taken
    private const string None = "GRPC_SECRET is not set";
    private const string Short = "GRPC_SECRET is shorter than 16 characters";
    private const string Sample = "GRPC_SECRET is a sample's text";

    // A port that other machines can reach needs a secret: what is wrong, or null for a server that may start.
    [TestCase("192.0.2.5", "", "192.0.2.5", "192.0.2.6", ExpectedResult = None)]
    [TestCase("0.0.0.0", "", "0.0.0.0", null, ExpectedResult = None)]
    [TestCase("::", "", "::", null, ExpectedResult = None)]
    [TestCase("0.0.0.0", "", "0.0.0.0", "world", ExpectedResult = None)]
    [TestCase("192.0.2.5", Long, "192.0.2.5", "192.0.2.6", ExpectedResult = null)]
    // Containers on several machines: no GRPC_BIND_IP, and the port follows MS2_BIND_IP.
    [TestCase("0.0.0.0", "", null, "192.0.2.6", ExpectedResult = None)]
    [TestCase("0.0.0.0", "", null, "world.example.com", ExpectedResult = None)]
    [TestCase("0.0.0.0", "", "nonsense", "192.0.2.6", ExpectedResult = None)]
    [TestCase("0.0.0.0", Long, null, "192.0.2.6", ExpectedResult = null)]
    // A secret that is none.
    [TestCase("192.0.2.5", "0123456789abcde", "192.0.2.5", null, ExpectedResult = Short)]
    [TestCase("0.0.0.0", "password1", null, "192.0.2.6", ExpectedResult = Short)]
    [TestCase("192.0.2.5", "openssl rand -hex 32", "192.0.2.5", null, ExpectedResult = Sample)]
    [TestCase("192.0.2.5", "$(openssl rand -hex 32)", "192.0.2.5", null, ExpectedResult = Sample)]
    [TestCase("192.0.2.5", "<a random text>, 32 characters", "192.0.2.5", null, ExpectedResult = Sample)]
    [TestCase("192.0.2.5", "# the same on every machine", "192.0.2.5", null, ExpectedResult = Sample)]
    [TestCase("192.0.2.5", "xxxxxxxxxxxxxxxxxxxxxxxx", "192.0.2.5", null, ExpectedResult = Sample)]
    // compose.yml as it is, and one machine: they start, whatever the secret is.
    [TestCase("0.0.0.0", "", null, "world", ExpectedResult = null)]
    [TestCase("0.0.0.0", "short", null, "world", ExpectedResult = null)]
    [TestCase("127.0.0.1", "", null, null, ExpectedResult = null)]
    [TestCase("127.0.0.1", "short", "127.0.0.1", "127.0.0.1", ExpectedResult = null)]
    [TestCase("127.0.0.1", "", null, "192.0.2.6", ExpectedResult = null)] // out of reach: a warning, see StartWarnings
    public string? StartProblem(string address, string secret, string? setting, string? peer) {
        string? problem = GrpcSecret.Problem(IPAddress.Parse(address), secret, setting, null, peer, "127.0.0.1");
        if (problem == null) {
            return null;
        }
        // It names the open address, the setting to write and how to make one; never the secret that was refused.
        Assert.That(problem, Does.Contain($"listens on {address}").And.Contain("GRPC_SECRET=").And.Contain("the same on every machine")
            .And.Contain("\"openssl rand -hex 32\" makes one"));
        if (secret.Length > 0) {
            Assert.That(problem.Replace("\"openssl rand -hex 32\" makes one", "").Replace("GRPC_SECRET=<a random text> into .env, the same on every machine", ""),
                Does.Not.Contain(secret));
        }
        return new[] { None, Short, Sample }.Single(problem.Contains);
    }

    // The way to close the port names the setting that opens it.
    [TestCase("192.0.2.5", null, true, false)]
    [TestCase(null, "192.0.2.6", false, true)]
    [TestCase("192.0.2.5", "192.0.2.6", true, true)]
    public void TheProblemSaysHowToCloseThePort(string? setting, string? peer, bool bind, bool peers) {
        string close = GrpcSecret.Problem(IPAddress.Parse("192.0.2.5"), "", setting, peer)!.Split('\n').Single(line => line.Contains("To close it"));
        Assert.That(close.Contains("take GRPC_BIND_IP out of .env"), Is.EqualTo(bind));
        Assert.That(close.Contains("GRPC_WORLD_IP, GRPC_LOGIN_IP and GRPC_GAME_IP in .env to 127.0.0.1"), Is.EqualTo(peers));
    }

    private const string Shut = "servers on other hosts need";
    private const string Unread = "is not an IP address";

    // What a server that starts says of its settings.
    [TestCase("127.0.0.1", null, "192.0.2.6", ExpectedResult = new[] { Shut })]
    [TestCase("127.0.0.1", "nonsense", null, ExpectedResult = new[] { Unread })]
    [TestCase("127.0.0.1", "nonsense", "192.0.2.6", ExpectedResult = new[] { Unread, Shut })]
    [TestCase("0.0.0.0", "nonsense", "192.0.2.6", ExpectedResult = new[] { Unread })]
    [TestCase("192.0.2.5", "192.0.2.5", "192.0.2.6", ExpectedResult = new string[0])]
    [TestCase("0.0.0.0", null, "world", ExpectedResult = new string[0])]
    [TestCase("127.0.0.1", null, null, ExpectedResult = new string[0])]
    public string[] StartWarnings(string address, string? setting, string? peer) {
        return GrpcSecret.SettingWarnings(IPAddress.Parse(address), setting, null, peer, "127.0.0.1")
            .Select(line => new[] { Shut, Unread }.Single(line.Contains)).ToArray();
    }

    [TestCase("one secret", "one secret", StatusCode.OK)]
    [TestCase("one secret", "another", StatusCode.Unauthenticated)]
    [TestCase("one secret", "", StatusCode.Unauthenticated)]
    [TestCase("", "", StatusCode.OK)]
    [TestCase("", "one secret", StatusCode.OK)] // a server not set up yet takes the calls of one that is
    [TestCase("not ascii: \u00e9 \n", "not ascii: \u00e9 \n", StatusCode.OK)]
    public async Task ACallNeedsTheServersSecret(string server, string client, StatusCode expected) {
        await using WebApplication app = await Start(server, out string address);

        using GrpcChannel channel = GrpcChannel.ForAddress(address);
        var direct = new Health.HealthClient(channel.WithGrpcSecret(client));
        Assert.That(Status(() => direct.Check(new HealthCheckRequest())), Is.EqualTo(expected), "channel, blocking");
        Assert.That(await StatusAsync(direct), Is.EqualTo(expected), "channel, async");

        var services = new ServiceCollection();
        services.AddGrpcClient<Health.HealthClient>(options => options.Address = new Uri(address)).AddGrpcSecret(client);
        await using ServiceProvider provider = services.BuildServiceProvider();
        var made = provider.GetRequiredService<Health.HealthClient>();
        Assert.That(Status(() => made.Check(new HealthCheckRequest())), Is.EqualTo(expected), "factory, blocking");
        Assert.That(await StatusAsync(made), Is.EqualTo(expected), "factory, async");
    }

    // The caller's own headers and deadline stay.
    [Test]
    public async Task TheCallersOptionsStay() {
        await using WebApplication app = await Start("one secret", out string address);
        using GrpcChannel channel = GrpcChannel.ForAddress(address);
        var client = new Health.HealthClient(channel.WithGrpcSecret("one secret"));

        client.Check(new HealthCheckRequest(), new Grpc.Core.Metadata { { "x-own", "1" } }, DateTime.UtcNow.AddSeconds(20));

        FakeHealth health = app.Services.GetRequiredService<FakeHealth>();
        Assert.That(health.Own, Is.EqualTo("1"));
        Assert.That(health.Deadline, Is.LessThan(DateTime.UtcNow.AddSeconds(30)));
    }

    private sealed class FakeHealth : Health.HealthBase {
        public string? Own;
        public DateTime Deadline;

        public override Task<HealthCheckResponse> Check(HealthCheckRequest request, ServerCallContext context) {
            Own = context.RequestHeaders.GetValue("x-own");
            Deadline = context.Deadline;
            return Task.FromResult(new HealthCheckResponse { Status = HealthCheckResponse.Types.ServingStatus.Serving });
        }
    }

    private static StatusCode Status(Action call) {
        try {
            call();
            return StatusCode.OK;
        } catch (RpcException ex) {
            return ex.StatusCode;
        }
    }

    private static async Task<StatusCode> StatusAsync(Health.HealthClient client) {
        try {
            await client.CheckAsync(new HealthCheckRequest());
            return StatusCode.OK;
        } catch (RpcException ex) {
            return ex.StatusCode;
        }
    }

    private static Task<WebApplication> Start(string secret, out string address) {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint) probe.LocalEndpoint).Port;
        probe.Stop();
        address = $"http://127.0.0.1:{port}";

        WebApplicationBuilder builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, port, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc(options => GrpcSecret.Check(options, secret));
        builder.Services.AddSingleton<FakeHealth>();
        WebApplication app = builder.Build();
        app.MapGrpcService<FakeHealth>();
        return Started(app);
    }

    private static async Task<WebApplication> Started(WebApplication app) {
        await app.StartAsync();
        return app;
    }
}
