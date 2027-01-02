using System;
using System.Globalization;
using System.Net;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Maple2.Database.Context;
using Maple2.Database.Storage;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Modules;
using Maple2.Server.Core.Network;
using Maple2.Server.Global.Service;
using Maple2.Server.Login.Service;
using Maple2.Server.World;
using Maple2.Server.World.Containers;
using Maple2.Server.World.Rates;
using Maple2.Server.World.Service;
using Maple2.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Maple2.Server.World.Login;
using Maple2.Server.World.Restart;
using MySqlConnector;
using Serilog;

// Force Globalization to en-US because we use periods instead of commas for decimals. CurrentCulture covers only
// this thread; the field, pool and timer threads take the default.
CultureInfo.CurrentCulture = CultureInfo.DefaultThreadCurrentCulture = new("en-US");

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
// The same for a metadata database that was filled for the other client. Its game database is looked at below.
if (DataDbModule.OtherClient() is { } otherClientData) {
    Console.Error.WriteLine(otherClientData);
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
RegisterSetting.Warn();

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseKestrel(options => {
    options.Listen(new IPEndPoint(Target.GrpcBindAddress, Target.GrpcWorldPort), listen => {
        listen.Protocols = HttpProtocols.Http2;
    });
});

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(dispose: true);

builder.Services.AddGrpc(GrpcSecret.Check);
builder.Services.AddMemoryCache();

builder.Services.AddGrpcClient<Login.LoginClient>(options => {
    string loginService = Environment.GetEnvironmentVariable("GRPC_LOGIN_IP") ?? IPAddress.Loopback.ToString();
    options.Address = new Uri($"http://{loginService}:{Target.GrpcLoginPort}");
}).AddGrpcSecret().AddGrpcReconnect().AddInterceptor(() => DefaultDeadline.Login);

builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
builder.Host.ConfigureContainer<ContainerBuilder>(autofac => {
    // Database
    autofac.RegisterModule<GameDbModule>();
    autofac.RegisterModule<DataDbModule>();

    autofac.RegisterType<ChannelClientLookup>()
        .SingleInstance();
    autofac.RegisterType<PlayerInfoLookup>()
        .SingleInstance();
    autofac.RegisterType<GuildLookup>()
        .SingleInstance();
    autofac.RegisterType<PartyLookup>()
        .SingleInstance();
    autofac.RegisterType<GroupChatLookup>()
        .SingleInstance();
    autofac.RegisterType<PartySearchLookup>()
        .SingleInstance();
    autofac.RegisterType<ClubLookup>()
        .SingleInstance();
    autofac.RegisterType<BlackMarketLookup>()
        .SingleInstance();
    autofac.RegisterType<GlobalPortalLookup>()
        .SingleInstance();
    autofac.RegisterType<WorldBossLookup>()
        .SingleInstance();
    autofac.RegisterType<FieldWarLookup>()
        .SingleInstance();
    autofac.RegisterType<PlayerConfigLookUp>()
        .SingleInstance();
    autofac.RegisterType<PvpLookup>()
        .SingleInstance();
    autofac.RegisterType<GuildVsGameLookup>()
        .SingleInstance();
    autofac.RegisterType<GuildPvpLookup>()
        .SingleInstance();
    autofac.RegisterType<WorldChampionLookup>()
        .SingleInstance();
    // The rates of the server (the GM rates command).
    autofac.Register(context => new ServerRates(new RatesStore(context.Resolve<GameStorage>())))
        .SingleInstance();

    // The web login's tickets and failed tries (GlobalService.IssueTicket and the ticket login).
    autofac.Register(_ => new LoginTickets())
        .SingleInstance();
    autofac.Register(_ => new LoginTryLimiter())
        .SingleInstance();
    // The planned restart (the GM restart command) and the notes players come back with.
    autofac.Register(context => new RestartPlans(new RestartStore(context.Resolve<GameStorage>())))
        .SingleInstance();

    // Register WorldServer and inject dependencies
    autofac.RegisterType<WorldServer>()
        .AsSelf()
        .As<ILoginGate>()
        .OnActivated(e => {
            var channelLookup = e.Context.Resolve<ChannelClientLookup>();
            var playerInfoLookup = e.Context.Resolve<PlayerInfoLookup>();
            var partyLookup = e.Context.Resolve<PartyLookup>();
            channelLookup.InjectDependencies(e.Instance, playerInfoLookup);
            e.Instance.UseRates(e.Context.Resolve<ServerRates>());
            e.Instance.UseTables(e.Context.Resolve<TableMetadataStorage>());
        })
        .SingleInstance();
});

// A start that is refused: the reason, then exit code 1. Started outside its own directory the server has no log
// settings, and so no log; the console says it then.
void Refuse(string reason, Exception? ex = null) {
    Log.Fatal(ex, "{Reason}", reason);
    if (!configRoot.GetSection("Serilog").Exists()) {
        Console.Error.WriteLine(ex == null ? reason : $"{reason}: {ex.Message}");
    }
    Log.CloseAndFlush();
    Environment.Exit(1);
}

const string noDatabase = "The database does not answer (DB_IP, DB_PORT, DB_USER, DB_PASSWORD, GAME_DB_NAME in .env)";

// The build already asks the database for its version.
WebApplication Build() {
    try {
        return builder.Build();
    } catch (Exception ex) {
        for (Exception? cause = ex; cause != null; cause = cause.InnerException) {
            if (cause is MySqlException) {
                Refuse(noDatabase, cause);
            }
        }
        throw;
    }
}

WebApplication app = Build();

// Both before anything of the World exists: its start changes rows (every character offline, the resets).
var gameDb = app.Services.GetAutofacRoot().ResolveNamed<DbContextOptions>(GameDbModule.NAME);
WorldLock worldLock = null!;
try {
    using var context = new Ms2Context(gameDb);
    worldLock = new WorldLock(context.Database.GetConnectionString()!, Log.ForContext<WorldLock>());
    MigrationCheck migrations = MigrationCheck.Of(context);
    if (migrations.Newer is { } newer) {
        Log.Error("{Newer}", newer);
    }
    if (migrations.Pending is { } pending) {
        Refuse(pending);
    }
    if (worldLock.Take() is { } taken) {
        Refuse(taken);
    }
    if (StoredClientVersion.Problem(context, ClientVersion.Number, store: true, notStored: ex => Log.Warning(ex,
            "The client version could not be written into the game database; the next start tries it again")) is { } otherClient) {
        Refuse(otherClient);
    }
} catch (Exception ex) when (GameDbModule.IsDatabase(ex)) {
    Refuse(noDatabase, ex);
}
worldLock.Watch(() => {
    Environment.ExitCode = 1;
    app.Lifetime.StopApplication();
});

app.Services.GetRequiredService<WorldServer>().StopProcess = app.Lifetime.StopApplication;
app.UseRouting();
app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client.");
app.MapGrpcService<WorldService>();
app.MapGrpcService<GlobalService>();

IHostApplicationLifetime lifetime = app.Lifetime;
lifetime.ApplicationStopping.Register(() => {
    Log.Information("WorldServer stopping");
    WorldServer world = app.Services.GetRequiredService<WorldServer>();
    world.Stop();
    lifetime.StopApplication();
});
// The player config saves still waiting for the db, once the gRPC server takes no more calls (a logout that comes in
// while the World stops is still written).
lifetime.ApplicationStopped.Register(() => {
    if (!app.Services.GetRequiredService<PlayerConfigLookUp>().Flush(TimeSpan.FromSeconds(10))) {
        Log.Warning("Player config saves not all written to the db before the stop");
    }
});


ILifetimeScope root = app.Services.GetAutofacRoot();
var gameStorage = root.Resolve<GameStorage>();
var mapStorage = root.Resolve<MapMetadataStorage>();

using (GameStorage.Request db = gameStorage.Context()) {
    if (!db.InitUgcMap(mapStorage.GetAllUgc())) {
        // Not a return: the World's threads run by now and would keep the process, and with it the lock, for ever.
        Refuse("Failed to initialize UgcMap");
    }
}

using IDisposable? windowClose = ConsoleWindow.StopOnClose(app.Lifetime);
await app.RunAsync();
// Last: the next World may start once nothing of this one writes any more. A process that ends any other way frees the
// lock with its connection.
worldLock.Dispose();
