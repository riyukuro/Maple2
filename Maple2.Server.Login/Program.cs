using System;
using System.Globalization;
using System.IO;
using System.Net;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Maple2.Database.Context;
using Maple2.Server.Login;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;
using System.Reflection;
using Maple2.Database.Storage;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Modules;
using Maple2.Server.Core.Network;
using Maple2.Server.Core.PacketHandlers;
using Maple2.Server.Login.Service;
using Maple2.Server.Login.Session;
using Microsoft.Extensions.DependencyInjection;
using Maple2.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;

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
// The same for a file for the server list that a client would not show (SERVER_INFO).
if (ServerInfo.Problem() is { } serverInfoProblem) {
    Console.Error.WriteLine(serverInfoProblem);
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
    Action<ListenOptions> grpc = listen => listen.Protocols = HttpProtocols.Http2;
    if (Target.GrpcBindAddress.Equals(IPAddress.Loopback)) {
        options.ListenLocalhost(Target.GrpcLoginPort, grpc);
    } else {
        options.Listen(new IPEndPoint(Target.GrpcBindAddress, Target.GrpcLoginPort), grpc);
    }
});

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(dispose: true);

builder.Services.AddGrpc(GrpcSecret.Check);
builder.Services.RegisterModule<WorldClientModule>();
builder.Services.AddMemoryCache();

builder.Services.AddSingleton<LoginServer>(provider => new LoginServer(
    provider.GetRequiredService<PacketRouter<LoginSession>>(),
    provider.GetRequiredService<IComponentContext>(),
    provider.GetRequiredService<GameStorage>(),
    provider.GetRequiredService<ServerTableMetadataStorage>()
));
builder.Services.AddHostedService<LoginServer>(provider => provider.GetService<LoginServer>()!);

builder.Services.AddGrpcHealthChecks();
builder.Services.Configure<HealthCheckPublisherOptions>(options => {
    options.Delay = TimeSpan.Zero;
    options.Period = TimeSpan.FromSeconds(10);
});
builder.Services.AddHealthChecks()
    .AddCheck<LoginServer>("login_health_check");

builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
builder.Host.ConfigureContainer<ContainerBuilder>(autofac => {
    // Database
    autofac.RegisterModule<GameDbModule>();
    autofac.RegisterModule<DataDbModule>();

    autofac.RegisterType<PacketRouter<LoginSession>>()
        .As<PacketRouter<LoginSession>>()
        .SingleInstance();

    autofac.RegisterSession<LoginSession>();

    // Make all packet handlers available to PacketRouter
    PacketHandlerScan.Register<LoginSession>(autofac, Assembly.GetExecutingAssembly());
});


WebApplication app = builder.Build();
app.UseRouting();
app.MapGet("/", () => "Communication with gRPC endpoints must be made through a gRPC client.");
app.MapGrpcService<LoginService>();

using IDisposable? windowClose = ConsoleWindow.StopOnClose(app.Lifetime);
await app.RunAsync();
