using System;
using System.Globalization;
using System.Net;
using System.Reflection;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Autofac.Features.AttributeFilters;
using Grpc.Core;
using Grpc.Net.Client;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Modules;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Game;
using Maple2.Server.Game.Commands;
using Maple2.Server.Game.DebugGraphics;
using Maple2.Server.Game.Manager.Field;
using Maple2.Server.Game.Service;
using Maple2.Server.Game.Session;
using Maple2.Server.Game.Util;
using Maple2.Server.Game.Util.Sync;
using Maple2.Server.World.Service;
using Maple2.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using WorldClient = Maple2.Server.World.Service.World.WorldClient;

// Force Globalization to en-US because we use periods instead of commas for decimals. CurrentCulture covers only
// this thread; the field, pool and timer threads take the default.
CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new("en-US");
Console.OutputEncoding = System.Text.Encoding.UTF8;

DotEnv.Load();
// An unknown LOCALE stops the server with one line instead of Target's type-initializer stack trace.
if (!Locale.TryRead(out _, out string localeError)) {
    Console.Error.WriteLine(localeError);
    Environment.Exit(1);
}
// The same for a CLIENT_VERSION that is neither client's or does not go with LOCALE.
if (ClientVersion.Problem() is { } versionError) {
    Console.Error.WriteLine(versionError);
    Environment.Exit(1);
}
// The same for a missing database setting, or one name for both databases.
if (DatabaseSettings.Problem() is { } databaseProblem) {
    Console.Error.WriteLine(databaseProblem);
    Environment.Exit(1);
}
// The same for an internal port that other machines reach without a secret (GRPC_SECRET), before any port is open.
if (GrpcSecret.Problem() is { } secretProblem) {
    Console.Error.WriteLine(secretProblem);
    Environment.Exit(1);
}
// The same for a database of the other client.
if ((GameDbModule.OtherClient() ?? DataDbModule.OtherClient()) is { } otherClient) {
    Console.Error.WriteLine(otherClient);
    Environment.Exit(1);
}
// The same for a data pack that can not be offered (DATA_PACK).
if (ServerData.Problem() is { } serverDataProblem) {
    Console.Error.WriteLine(serverDataProblem);
    Environment.Exit(1);
}

IConfigurationRoot configRoot = new ConfigurationBuilder()
    .SetBasePath(Directory.GetCurrentDirectory())
    .AddJsonFile("appsettings.json", true, true)
    .Build();
Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(configRoot)
    .CreateLogger();
GrpcSecret.WarnOfSettings();

// Check for the --instanced parameter
bool overrideInstanced = args.Contains("--instanced");

AddChannelResponse? response = null;
string instance = Guid.NewGuid().ToString("N");
const int maxRetries = 3;
const int delayMs = 5000;
int attempt = 0;

// GAME_CHANNEL names the channel id this Game server is started for: the World server gives it that id or none.
// Unset, the World server picks the id (the smallest free one).
string? namedChannelEnv = Environment.GetEnvironmentVariable("GAME_CHANNEL");
int? namedChannel = ChannelRegisterRules.NamedChannel(namedChannelEnv, overrideInstanced || Target.InstancedContent);
if (!string.IsNullOrEmpty(namedChannelEnv) && namedChannel == null) {
    // A non-zero exit code: a supervisor that restarts a failed server does not read it as a clean stop.
    Environment.ExitCode = 2;
    Log.Error("GAME_CHANNEL={Value} is not a channel id for this Game server (0 for instanced content, else 1 and up); exit code {Code}", namedChannelEnv, Environment.ExitCode);
    return;
}

// Without its map rows or navmesh files the server would open its port and refuse every player. Looked at before the
// World server is asked for a channel: one that was given out stays taken for its start grace.
var dataDb = new DataDbModule();
MetadataContext metadata = dataDb.Open();
if (!MapFilesCheck.Run(new MapMetadataStorage(metadata), new MapEntityStorage(metadata), Log.Logger)) {
    Environment.ExitCode = MapFilesCheck.EXIT_CODE;
    Log.Error("This Game server does not start; exit code {Code}", Environment.ExitCode);
    return;
}
long askedSince = Environment.TickCount64;

GrpcChannel channel = GrpcChannel.ForAddress(Target.GrpcWorldUri);
var worldClient = new WorldClient(channel.WithGrpcSecret());
while (attempt < maxRetries) {
    try {
        var request = new AddChannelRequest {
            GameIp = Target.GameIp.ToString(),
            GrpcGameIp = Target.GrpcGameIp,
            InstancedContent = overrideInstanced || Target.InstancedContent,
            Instance = instance,
        };
        if (namedChannel is int named) {
            request.Channel = named;
        }
        response = worldClient.AddChannel(request, deadline: DateTime.UtcNow + DefaultDeadline.World.Wait);
        // The World server still gives the named id to another Game server (one that stopped while it started
        // keeps it until its start grace ends): asked again, for a bounded time.
        if (namedChannel != null && response.GamePort == 0 &&
            ChannelRegisterRules.AskForNamedChannelAgain(Environment.TickCount64 - askedSince)) {
            Log.Warning("The World server gives channel {Channel} to another Game server; asking again in {Delay} ms", namedChannel, ChannelRegisterRules.RegisterIntervalMs);
            await Task.Delay(ChannelRegisterRules.RegisterIntervalMs);
            continue;
        }
        break; // Success
    } catch (RpcException e) {
        attempt++;
        Log.Warning("Failed to get port information from World Server. Attempt {Attempt} of {MaxRetries}.", attempt, maxRetries);
        if (attempt < maxRetries) {
            await Task.Delay(delayMs);
        }
    }
}

if (response == null || response.GamePort == 0) {
    if (response != null && namedChannel != null) {
        Environment.ExitCode = 3;
        Log.Error("The World server did not give channel {Channel} to this Game server; exit code {Code}", namedChannel, Environment.ExitCode);
        return;
    }
    Log.Error("Failed to add channel to World Server. Is the World Server running?");
    return;
}

// The World server ends a pending channel whose Game server does not answer within its start grace. Until this
// host has started (WorldLinkService registers from then on), the Game server registers again every few seconds:
// each register starts that grace again, so a slow start keeps its id.
int startChannel = response.GameChannel;
int startRegistering = 0;
var startRegister = new System.Threading.Timer(_ => {
    if (Interlocked.Exchange(ref startRegistering, 1) == 1) {
        return;
    }
    try {
        worldClient.AddChannel(new AddChannelRequest {
            GameIp = Target.GameIp.ToString(),
            GrpcGameIp = Target.GrpcGameIp,
            InstancedContent = overrideInstanced || Target.InstancedContent,
            Channel = startChannel,
            Instance = instance,
        }, deadline: DateTime.UtcNow.AddSeconds(5));
    } catch (RpcException) {
        // WorldLinkService handles a World server that does not answer, once the host runs.
    } finally {
        Volatile.Write(ref startRegistering, 0);
    }
}, null, ChannelRegisterRules.RegisterIntervalMs, ChannelRegisterRules.RegisterIntervalMs);

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseKestrel(options => {
    options.Listen(new IPEndPoint(Target.GrpcBindAddress, response.GrpcPort), listen => {
        listen.Protocols = HttpProtocols.Http2;
    });
});
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(dispose: true);

IGraphicsContext debugGraphicsContext = new HeadlessGraphicsContext();

builder.Services.AddGrpc(GrpcSecret.Check);
builder.Services.RegisterModule<GameWorldClientModule>();
builder.Services.AddSingleton<GameServer>(provider => new GameServer(
    provider.GetRequiredService<FieldManager.Factory>(),
    provider.GetRequiredService<PacketRouter<GameSession>>(),
    provider.GetRequiredService<IComponentContext>(),
    provider.GetRequiredService<GameStorage>(),
    provider.GetRequiredService<ItemMetadataStorage>(),
    provider.GetRequiredService<TableMetadataStorage>(),
    provider.GetRequiredService<ServerTableMetadataStorage>(),
    debugGraphicsContext,
    response.GamePort,
    response.GameChannel,
    overrideInstanced || Target.InstancedContent
));
builder.Services.AddHostedService<GameServer>(provider => provider.GetService<GameServer>()!);

// A World server that was restarted knows no channel and no player: this channel registers again under its own id
// and reports its sessions.
builder.Services.AddSingleton<WorldLink>(provider => {
    var server = provider.GetRequiredService<GameServer>();
    var world = provider.GetRequiredService<WorldClient>();
    var lifetime = provider.GetRequiredService<IHostApplicationLifetime>();
    server.StopProcess = lifetime.StopApplication;
    return new WorldLink(response.GameChannel, () => {
        AddChannelResponse again = world.AddChannel(new AddChannelRequest {
            GameIp = Target.GameIp.ToString(),
            GrpcGameIp = Target.GrpcGameIp,
            InstancedContent = overrideInstanced || Target.InstancedContent,
            Channel = response.GameChannel,
            Instance = instance,
        }, deadline: DateTime.UtcNow.AddSeconds(5));
        return (again.GameChannel, again.Known);
    }, () => server.AnnounceSessions(world), () => lifetime.ApplicationStopping.IsCancellationRequested);
});
builder.Services.AddHostedService<WorldLinkService>();

builder.Services.AddGrpcHealthChecks();
builder.Services.Configure<HealthCheckPublisherOptions>(options => {
    options.Delay = TimeSpan.Zero;
    options.Period = TimeSpan.FromSeconds(10);
});
builder.Services.AddHealthChecks()
    .AddCheck<GameServer>("game_channel_health_check");

builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
builder.Host.ConfigureContainer<ContainerBuilder>(autofac => {
    autofac.RegisterType<PacketRouter<GameSession>>()
        .As<PacketRouter<GameSession>>()
        .SingleInstance();
    autofac.RegisterSession<GameSession>();
    autofac.RegisterType<ItemStatsCalculator>()
        .PropertiesAutowired()
        .SingleInstance();
    autofac.RegisterType<TriggerCache>()
        .PropertiesAutowired()
        .SingleInstance();
    autofac.RegisterType<NpcReadAhead>()
        .SingleInstance();
    autofac.RegisterType<PlayerInfoStorage>()
        .SingleInstance();
    autofac.RegisterType<TaxiRouteStorage>()
        .SingleInstance();
    autofac.RegisterInstance(debugGraphicsContext);

    // Database
    autofac.RegisterModule<GameDbModule>();
    autofac.RegisterModule(dataDb);
    autofac.RegisterModule<WebDbModule>();

    // Make all packet handlers available to PacketRouter
    PacketHandlerScan.Register<GameSession>(autofac, Assembly.GetExecutingAssembly());

    // ChatCommand Handlers
    autofac.RegisterType<CommandRouter>();

    autofac.RegisterAssemblyTypes(typeof(CommandRouter).Assembly)
        .PublicOnly()
        .WithAttributeFiltering()
        .Where(type => typeof(GameCommand)
            .IsAssignableFrom(type) && !type.IsAbstract)
        .As<GameCommand>()
        .PropertiesAutowired();

    // Managers
    autofac.RegisterType<FieldManager.Factory>()
        .PropertiesAutowired()
        .SingleInstance();
});

WebApplication app = builder.Build();
app.Lifetime.ApplicationStarted.Register(() => startRegister.Dispose());
app.Lifetime.ApplicationStopping.Register(() => startRegister.Dispose());
// Map data from an ingest of another layout stops here instead of being misread.
app.Services.GetRequiredService<MapDataStorage>().CheckFormat();
// Read here, not on a field's thread at a player's first action.
// The storages themselves are made outside the steps: a missing table row stops the start with its name.
var achievements = app.Services.GetRequiredService<AchievementMetadataStorage>();
var quests = app.Services.GetRequiredService<QuestMetadataStorage>();
var items = app.Services.GetRequiredService<ItemMetadataStorage>();
var banWords = app.Services.GetRequiredService<BanWordStorage>();
var tables = app.Services.GetRequiredService<TableMetadataStorage>();
GameServer.WarnWithoutCubeTraps(tables.CubeTrapTable, Log.Logger);
var firstReads = app.Services.GetRequiredService<MetadataFirstReads>();
var start = new StartReads(TimeSpan.FromMinutes(1), Log.Logger);
start.Step("trophies", () => achievements.Load().Count);
start.Step("quests", () => quests.GetQuests().Count());
start.Step("housing trophies", () => items.HousingTrophies().Count);
start.Step("banned words", () => banWords.LoadStaticWords());
start.Step("lapenshard skills", () => SkillCastCheck.ShardSkills(tables.LapenshardUpgradeTable, items).Count);
foreach ((string rows, Func<int> read) in firstReads.Steps()) {
    start.Step(rows, read);
}
start.End();
app.UseRouting();
app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client.");
app.MapGrpcService<ChannelService>();
app.MapGrpcHealthChecksService();

using IDisposable? windowClose = ConsoleWindow.StopOnClose(app.Lifetime);
await app.RunAsync();
