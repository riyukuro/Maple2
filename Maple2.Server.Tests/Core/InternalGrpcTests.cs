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

    private const string Open = "without a GRPC_SECRET";
    private const string Shut = "servers on other hosts need";
    private const string Unread = "is not an IP address";

    // A port other machines can reach without a secret is named in the log, once.
    [TestCase("192.0.2.5", "", "192.0.2.5", "192.0.2.6", ExpectedResult = new[] { Open })]
    [TestCase("0.0.0.0", "", "0.0.0.0", null, ExpectedResult = new[] { Open })]
    [TestCase("::", "", "::", null, ExpectedResult = new[] { Open })]
    [TestCase("192.0.2.5", "a secret", "192.0.2.5", "192.0.2.6", ExpectedResult = new string[0])]
    // Containers on several machines: no GRPC_BIND_IP, and the port follows MS2_BIND_IP.
    [TestCase("0.0.0.0", "", null, "192.0.2.6", ExpectedResult = new[] { Open })]
    [TestCase("0.0.0.0", "", null, "world.example.com", ExpectedResult = new[] { Open })]
    [TestCase("0.0.0.0", "", "nonsense", "192.0.2.6", ExpectedResult = new[] { Unread, Open })]
    [TestCase("0.0.0.0", "a secret", null, "192.0.2.6", ExpectedResult = new string[0])]
    // compose.yml as it is, and one machine.
    [TestCase("0.0.0.0", "", null, "world", ExpectedResult = new string[0])]
    [TestCase("127.0.0.1", "", null, null, ExpectedResult = new string[0])]
    [TestCase("127.0.0.1", "", "127.0.0.1", "127.0.0.1", ExpectedResult = new string[0])]
    // Peers elsewhere that cannot reach this one.
    [TestCase("127.0.0.1", "", null, "192.0.2.6", ExpectedResult = new[] { Shut })]
    [TestCase("127.0.0.1", "", "nonsense", null, ExpectedResult = new[] { Unread })]
    public string[] StartWarnings(string address, string secret, string? setting, string? peer) {
        return GrpcSecret.SettingWarnings(IPAddress.Parse(address), secret, setting, null, peer, "127.0.0.1")
            .Select(line => new[] { Open, Shut, Unread }.Single(line.Contains)).ToArray();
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
