using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using Autofac;
using Autofac.Extensions.DependencyInjection;
using Maple2.Database.Context;
using Maple2.Server.Core.Constants;
using Maple2.Server.Core.Helpers;
using Maple2.Server.Core.Modules;
using Maple2.Server.Core.Network;
using Maple2.Server.Login.Service;
using Maple2.Tools;
using Maple2.Server.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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

int.TryParse(Environment.GetEnvironmentVariable("WEB_PORT") ?? "4000", out int webPort);

WebApplicationBuilder builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseKestrel(options => {
    options.Listen(new IPEndPoint(Target.BindAddress, webPort), listen => {
        listen.Protocols = HttpProtocols.Http1;
    });
    // HTTPS (the web login's ticket endpoint, LoginTicketController) when WEB_HTTPS_PORT and a PEM certificate chain
    // and key (WEB_HTTPS_CERT, WEB_HTTPS_KEY) are set.
    if (int.TryParse(Environment.GetEnvironmentVariable("WEB_HTTPS_PORT"), out int httpsPort) && httpsPort > 0) {
        string? certPath = Environment.GetEnvironmentVariable("WEB_HTTPS_CERT");
        string? keyPath = Environment.GetEnvironmentVariable("WEB_HTTPS_KEY");
        if (string.IsNullOrEmpty(certPath) || string.IsNullOrEmpty(keyPath)) {
            Log.Logger.Error("WEB_HTTPS_PORT is set without WEB_HTTPS_CERT and WEB_HTTPS_KEY: no HTTPS");
        } else {
            (X509Certificate2 certificate, X509Certificate2Collection chain) = HttpsCertificate.Load(certPath, keyPath);
            options.Listen(new IPEndPoint(Target.BindAddress, httpsPort), listen => {
                listen.UseHttps(new HttpsConnectionAdapterOptions {
                    ServerCertificate = certificate,
                    ServerCertificateChain = chain,
                });
                listen.Protocols = HttpProtocols.Http1;
            });
        }
    }
});
builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = TimeSpan.FromSeconds(15));
builder.Services.AddMemoryCache(options => options.SizeLimit = Maple2.Server.Web.Controllers.WebController.WebCacheEntries);
builder.Services.AddControllers();

builder.Logging.ClearProviders();
builder.Logging.AddSerilog(dispose: true);

// The upload route asks the login server whether an account is on its character list (WebController.ProfileRefusal).
builder.Services.AddGrpcClient<Login.LoginClient>(options => {
    string loginService = Environment.GetEnvironmentVariable("GRPC_LOGIN_IP") ?? IPAddress.Loopback.ToString();
    options.Address = new Uri($"http://{loginService}:{Target.GrpcLoginPort}");
}).AddGrpcSecret().AddGrpcReconnect().AddInterceptor(() => DefaultDeadline.Login);

builder.Services.AddHostedService<Maple2.Server.Web.AbandonedUploads>();

// The web login asks the world for its tickets (LoginTicketController).
builder.Services.AddGrpcClient<Maple2.Server.Global.Service.Global.GlobalClient>(options => {
    options.Address = Target.GrpcWorldUri;
}).AddGrpcSecret().AddGrpcReconnect().AddInterceptor(() => DefaultDeadline.World);

builder.Host.UseServiceProviderFactory(new AutofacServiceProviderFactory());
builder.Host.ConfigureContainer<ContainerBuilder>(autofac => {
    // Database modules
    autofac.RegisterModule<WebDbModule>();
    autofac.RegisterModule<DataDbModule>();
    autofac.RegisterModule<GameDbModule>();
});

WebApplication app = builder.Build();
app.MapControllers();

var provider = app.Services.GetRequiredService<IActionDescriptorCollectionProvider>();
IEnumerable<ActionDescriptor> routes = provider.ActionDescriptors.Items
    .Where(x => x.AttributeRouteInfo != null);

Log.Logger.Debug("========== ROUTES ==========");
foreach (ActionDescriptor route in routes) {
    Log.Logger.Debug("{Route}", route.AttributeRouteInfo?.Template);
}

using IDisposable? windowClose = ConsoleWindow.StopOnClose(app.Lifetime);
await app.RunAsync();
