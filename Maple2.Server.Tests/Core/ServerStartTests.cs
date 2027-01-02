using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Maple2.Tools;

namespace Maple2.Server.Tests.Core;

// The servers' own programs, started with the settings of an internal port that other machines can reach. The database they
// are given is a listener of the test: the check comes before the first look at the database, and every port opens after it.
public class ServerStartTests {
    private static readonly string[] Servers = ["World", "Login", "Game"];
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(60);

    [Test]
    public async Task WithoutASecret_ItEndsWithAnErrorAndSaysWhy([ValueSource(nameof(Servers))] string server, [Values("", "short")] string secret,
        [Values] bool containers) {
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        using Process process = Start(server, secret, containers, database);
        try {
            Task<string> output = process.StandardOutput.ReadToEndAsync();
            Task<string> error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(Wait);

            Assert.That(process.ExitCode, Is.EqualTo(1), await output + await error);
            Assert.That(await error, Does.StartWith("The server does not start: its internal gRPC port would be open to other machines"));
            Assert.That((await error).TrimEnd().Split('\n'), Has.Length.EqualTo(3), "the message alone, no stack trace");
            Assert.That(await output, Does.Not.Contain("GRPC"));
            Assert.That(database.Pending(), Is.False, "it went on to the database");
        } finally {
            Stop(process);
        }
    }

    [Test]
    public async Task WithASecret_ItGoesOn([ValueSource(nameof(Servers))] string server, [Values] bool containers) {
        using var database = new TcpListener(IPAddress.Loopback, 0);
        database.Start();
        using Process process = Start(server, "0123456789abcdef", containers, database);
        try {
            Task<string> error = process.StandardError.ReadToEndAsync();
            _ = process.StandardOutput.ReadToEndAsync();
            Task<TcpClient> asked = database.AcceptTcpClientAsync();
            await Task.WhenAny(asked, process.WaitForExitAsync()).WaitAsync(Wait);
            Assert.That(asked.IsCompletedSuccessfully, Is.True, () => "it ended: " + error.Result);
            asked.Result.Dispose();
        } finally {
            Stop(process);
        }
    }

    private static Process Start(string server, string secret, bool containers, TcpListener database) {
        if (System.IO.File.Exists(Path.Combine(Paths.SOLUTION_DIR, ".env"))) {
            Assert.Ignore("the .env of this folder goes over the settings of the test");
        }
        // The dotnet this test runs in; the program of a server lies beside the tests.
        string dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var start = new ProcessStartInfo(dotnet) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, $"Maple2.Server.{server}.dll"));
        var settings = new Dictionary<string, string?> {
            ["DB_IP"] = "127.0.0.1",
            ["DB_PORT"] = ((IPEndPoint) database.LocalEndpoint).Port.ToString(),
            ["DB_USER"] = "root",
            ["DB_PASSWORD"] = "none",
            ["DATA_DB_NAME"] = "start-test-data",
            ["GAME_DB_NAME"] = "start-test-game",
            ["GRPC_SECRET"] = secret,
            // One machine of several, or a container of compose.yml whose World server is on another machine.
            ["GRPC_BIND_IP"] = containers ? null : "0.0.0.0",
            ["GRPC_WORLD_IP"] = containers ? "192.0.2.6" : null,
            ["GRPC_LOGIN_IP"] = null,
            ["GRPC_GAME_IP"] = null,
            ["MS2_BIND_IP"] = containers ? "0.0.0.0" : null,
            ["DOTNET_RUNNING_IN_CONTAINER"] = containers ? "true" : null,
        };
        foreach ((string name, string? value) in settings) {
            start.Environment[name] = value;
        }
        return Process.Start(start)!;
    }

    private static void Stop(Process process) {
        if (!process.HasExited) {
            process.Kill();
            process.WaitForExit();
        }
    }
}
